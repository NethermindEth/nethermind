// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Autofac;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.AuRa;
using Nethermind.Consensus.Scheduler;
using Nethermind.BeaconChain.Spec;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Config;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.KeyStore.Config;
using Nethermind.LightClient.Rpc;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery;
using Nethermind.Network.Enr;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols;
using Nethermind.Network.P2P.Subprotocols.Eth.V63;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V70.Messages;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Network.P2P.Subprotocols.Snap.V2.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Peers;
using Nethermind.Stats.Model;
using Nethermind.Trie;
using Nethermind.TxPool;
using NSubstitute;
using NSubstitute.Extensions;
using ISession = Nethermind.Network.P2P.ISession;
using Eth62Messages = Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Eth63Messages = Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Eth66Messages = Nethermind.Network.P2P.Subprotocols.Eth.V66.Messages;

namespace Nethermind.LightClient.Test;

public class TransportTests
{
    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_downloads_are_shared_without_sharing_caller_cancellation([Values] bool cancelLeader, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(static _ => 1024, token);
        using CancellationTokenSource leader = CancellationTokenSource.CreateLinkedTokenSource(token);
        using CancellationTokenSource follower = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken ownerToken = default;
        int fetched = 0;
        Task<int> Fetch(CancellationToken cancellation)
        {
            Interlocked.Increment(ref fetched);
            ownerToken = cancellation;
            return release.Task.WaitAsync(cancellation);
        }
        Hash256 hash = Keccak.Compute("shared verified payload");
        Task<int> first = cache.GetAsync(hash, Fetch, leader.Token);
        Task<int> second = cache.GetAsync(hash, Fetch, follower.Token);
        try
        {
            (cancelLeader ? leader : follower).Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await (cancelLeader ? first : second));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fetched, Is.EqualTo(1));
                Assert.That(ownerToken.IsCancellationRequested, Is.False);
                Assert.That((cancelLeader ? second : first).IsCompleted, Is.False);
            }
            release.SetResult(42);
            int surviving = await (cancelLeader ? second : first);
            int cached = await cache.GetAsync(hash, Fetch, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(surviving, Is.EqualTo(42));
                Assert.That(cached, Is.EqualTo(42));
                Assert.That(fetched, Is.EqualTo(1));
            }
        }
        finally { release.TrySetResult(42); }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_cache_does_not_retain_failed_downloads([Values] bool canceled, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(static _ => 1024, token);
        int fetched = 0;
        Task<int> Fetch(CancellationToken _) => ++fetched == 1
            ? canceled ? Task.FromCanceled<int>(new CancellationToken(true)) : Task.FromException<int>(new InvalidDataException("Invalid payload."))
            : Task.FromResult(42);
        Hash256 hash = Keccak.Compute("retry verified payload");

        if (canceled) await Assert.CatchAsync<OperationCanceledException>(async () => await cache.GetAsync(hash, Fetch, token));
        else await Assert.ThrowsAsync<InvalidDataException>(async () => await cache.GetAsync(hash, Fetch, token));

        int retried = await cache.GetAsync(hash, Fetch, token);
        int cached = await cache.GetAsync(hash, Fetch, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retried, Is.EqualTo(42));
            Assert.That(cached, Is.EqualTo(42));
            Assert.That(fetched, Is.EqualTo(2));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_cache_returns_oversized_values_without_retaining_them(
        [Values(PayloadCache<int>.Capacity, PayloadCache<int>.Capacity + 1)] long bytes, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(_ => bytes, token);
        int fetched = 0;
        Task<int> Fetch(CancellationToken _) => Task.FromResult(++fetched);
        Hash256 hash = Keccak.Compute("bounded verified payload");

        int first = await cache.GetAsync(hash, Fetch, token);
        int second = await cache.GetAsync(hash, Fetch, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(1));
            Assert.That(second, Is.EqualTo(bytes > PayloadCache<int>.Capacity ? 2 : 1));
            Assert.That(fetched, Is.EqualTo(bytes > PayloadCache<int>.Capacity ? 2 : 1));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_download_capacity_bounds_distinct_hashes_and_allows_shared_waiters([Values] bool cancelQueued, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(static _ => 1024, token);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int fetched = 0;
        Task<int> Fetch(CancellationToken cancellation)
        {
            Interlocked.Increment(ref fetched);
            return release.Task.WaitAsync(cancellation);
        }
        Task<int>[] active = Enumerable.Range(0, PayloadCache<int>.MaxDownloads)
            .Select(i => cache.GetAsync(Keccak.Compute($"payload {i}"), Fetch, token)).ToArray();
        Task<int> queued = cache.GetAsync(Keccak.Compute("queued payload"), Fetch, caller.Token);
        Task<int> shared = cache.GetAsync(Keccak.Compute("payload 0"), Fetch, token);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fetched, Is.EqualTo(PayloadCache<int>.MaxDownloads));
                Assert.That(queued.IsCompleted, Is.False);
                Assert.That(shared.IsCompleted, Is.False);
            }
            if (cancelQueued)
            {
                caller.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            }
            release.SetResult(42);
            int[] completed = await Task.WhenAll(active);
            int sharedResult = await shared;
            int? queuedResult = cancelQueued ? null : await queued;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Is.All.EqualTo(42));
                Assert.That(sharedResult, Is.EqualTo(42));
                if (!cancelQueued) Assert.That(queuedResult, Is.EqualTo(42));
                Assert.That(fetched, Is.EqualTo(PayloadCache<int>.MaxDownloads + (cancelQueued ? 0 : 1)));
            }
        }
        finally { release.TrySetResult(42); }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_shutdown_cancels_waiters_and_joins_unwinding_owners([Values] bool externalStop,
        [Values] bool independentDownload, CancellationToken token)
    {
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        PayloadCache<int> cache = new(static _ => 1024, stopping.Token);
        Hash256 retained = Keccak.Compute("retained payload");
        cache.SetVerified(retained, 17);
        TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Fetch(CancellationToken cancellation)
        {
            using CancellationTokenRegistration registration = cancellation.Register(() => canceled.TrySetResult());
            return await release.Task;
        }
        Task<int>[] active = Enumerable.Range(0, PayloadCache<int>.MaxDownloads)
            .Select(i => cache.GetAsync(Keccak.Compute($"stopping payload {i}"), Fetch, token, independentDownload)).ToArray();
        Task<int> queued = cache.GetAsync(Keccak.Compute("stopping queued payload"), Fetch, token, independentDownload);
        try
        {
            if (externalStop)
            {
                await stopping.CancelAsync();
                Assert.That(cache.TryGetValue(retained, out _), Is.False);
            }
            Task shutdown = cache.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(shutdown.IsCompleted, Is.False, "owners retain their data until they finish unwinding");
                Assert.That(cache.TryGetValue(retained, out _), Is.False);
            }
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            foreach (Task<int> caller in active)
                await Assert.CatchAsync<OperationCanceledException>(async () => await caller);

            release.SetResult(42);
            await shutdown;
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await cache.GetAsync(Keccak.Compute("after disposal"), Fetch, token));
        }
        finally
        {
            release.TrySetResult(42);
            await cache.DisposeAsync();
            await Task.WhenAll(active.Cast<Task>().Append(queued)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Transport_payload_cache_merges_downloads_and_isolates_caller_cancellation(
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken ownerToken = default;
        peers.Ordered[0].BeforeResponse = (_, cancellation) =>
        {
            ownerToken = cancellation;
            return release.Task.WaitAsync(cancellation);
        };
        Task first = peers.Request(context, caller.Token);
        await peers.Started.Reader.ReadAsync(token);
        Task second = peers.Request(context, token);
        try
        {
            caller.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await first);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ownerToken.IsCancellationRequested, Is.False);
                Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1 }));
            }
            release.SetResult();
            await second;
            await peers.Request(context, token);
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1 }));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_downloads_share_work_across_entry_points_without_sharing_caller_cancellation(
        [Values] bool rawFirst, [Values] bool cancelLeader, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource leader = CancellationTokenSource.CreateLinkedTokenSource(token);
        using CancellationTokenSource follower = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken ownerToken = default;
        peers.Ordered[0].BeforeResponse = (_, cancellation) =>
        {
            ownerToken = cancellation;
            return release.Task.WaitAsync(cancellation);
        };
        VerifiedHead head = peers.Head;
        Task<BlockHeader> Request(bool raw, CancellationToken cancellation) => raw
            ? peers.Transport.GetHeaderByHashAsync(new Hash256(head.BlockHash.ValueHash256), cancellation)
            : peers.Transport.GetHeaderAsync(head, cancellation);
        Task<BlockHeader> first = Request(rawFirst, leader.Token);
        await peers.Started.Reader.ReadAsync(token);
        Task<BlockHeader> second = Request(!rawFirst, follower.Token);
        try
        {
            await (cancelLeader ? leader : follower).CancelAsync();
            Assert.That(async () => await (cancelLeader ? first : second), Throws.InstanceOf<OperationCanceledException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ownerToken.IsCancellationRequested, Is.False);
                Assert.That((cancelLeader ? second : first).IsCompleted, Is.False);
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
            }
            release.SetResult();
            BlockHeader completed = await (cancelLeader ? second : first);
            BlockHeader cached = await peers.Transport.GetHeaderAsync(head with { Slot = head.Slot + 1 }, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed.Hash, Is.EqualTo(head.BlockHash));
                Assert.That(cached.Hash, Is.EqualTo(head.BlockHash));
                Assert.That(cached, Is.Not.SameAs(completed));
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)Task.WhenAll(first, second)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_cache_rechecks_each_callers_authenticated_metadata(
        [Values] bool cacheFirst, [Values] bool wrongNumber, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        VerifiedHead head = peers.Head;
        if (cacheFirst) await peers.Transport.GetHeaderByHashAsync(head.BlockHash, token);
        VerifiedHead inconsistent = wrongNumber ? head with { Number = head.Number + 1 }
            : head with { StateRoot = Keccak.Compute("inconsistent authenticated state root") };

        Assert.That(async () => await peers.Transport.GetHeaderAsync(inconsistent, token),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32000));

        BlockHeader recovered = await peers.Transport.GetHeaderAsync(head, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.Hash, Is.EqualTo(head.BlockHash));
            Assert.That(recovered.Number, Is.EqualTo(head.Number));
            Assert.That(recovered.StateRoot, Is.EqualTo(head.StateRoot));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_headers_do_not_share_peer_or_caller_fields(
        [Values] bool raw, [Values] bool emptyBloom, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BlockHeader original = peers.Header.Clone();
        original.ExtraData = [1, 2];
        original.Bloom = emptyBloom ? Bloom.Empty : new Bloom();
        if (!emptyBloom) original.Bloom.Bytes[0] = 1;
        original.Hash = original.CalculateHash();
        Hash256 hash = new(original.Hash.ValueHash256);
        peers.Headers[new Hash256(hash.ValueHash256)] = original;
        VerifiedHead head = new(peers.Head.Slot, original.Number, hash, new Hash256(original.StateRoot!.ValueHash256));
        ulong timestamp = original.Timestamp;
        byte[] bloom = original.Bloom.ReadOnlyBytes.ToArray();
        Task<BlockHeader> Read() => raw ? peers.Transport.GetHeaderByHashAsync(hash, token)
            : peers.Transport.GetHeaderAsync(head, token);
        BlockHeader first = await Read();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Not.SameAs(original));
            Assert.That(first.Bloom, Is.Not.SameAs(Bloom.Empty));
        }
        first.Number++;
        first.Timestamp++;
        first.StateRoot = Keccak.Zero;
        first.ExtraData[0] ^= 0xff;
        first.Bloom!.Bytes[0] ^= 0xff;
        original.Number++;
        original.Timestamp++;
        original.StateRoot = Keccak.Zero;
        original.ExtraData[1] ^= 0xff;
        if (emptyBloom) original.Bloom = new Bloom();
        original.Bloom.Bytes[1] ^= 0xff;

        BlockHeader second = await Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Not.SameAs(first).And.Not.SameAs(original));
            Assert.That(second.Hash, Is.EqualTo(head.BlockHash));
            Assert.That(second.Number, Is.EqualTo(head.Number));
            Assert.That(second.Timestamp, Is.EqualTo(timestamp));
            Assert.That(second.StateRoot, Is.EqualTo(head.StateRoot));
            Assert.That(second.ExtraData, Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(second.ExtraData, Is.Not.SameAs(first.ExtraData).And.Not.SameAs(original.ExtraData));
            Assert.That(second.Bloom, Is.Not.SameAs(first.Bloom).And.Not.SameAs(original.Bloom));
            Assert.That(second.Bloom!.ReadOnlyBytes.ToArray(), Is.EqualTo(bloom));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_headers_detach_the_aura_signature(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        AuRaBlockHeader wire = AuRaBlockHeader.UpgradeFrom(peers.Header);
        byte[] expected = new byte[65];
        expected[0] = 1;
        wire.AuRaSignature = expected.ToArray();
        Hash256 hash = wire.Hash = new(wire.CalculateHash());
        peers.Headers[new(hash.ValueHash256)] = wire;

        AuRaBlockHeader first = (AuRaBlockHeader)await peers.Transport.GetHeaderByHashAsync(hash, token);
        first.AuRaSignature![0] = 2;
        wire.AuRaSignature[1] = 3;

        AuRaBlockHeader repeated = (AuRaBlockHeader)await peers.Transport.GetHeaderByHashAsync(hash, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeated.AuRaSignature, Is.EqualTo(expected));
            Assert.That(repeated.CalculateHash(), Is.EqualTo(hash.ValueHash256));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_headers_keep_distinct_verified_heads_separate(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BlockHeader first = await peers.Transport.GetHeaderAsync(peers.Head, token);
        BlockHeader different = peers.Header.Clone();
        different.Number++;
        different.ParentHash = new Hash256(peers.Header.Hash!.ValueHash256);
        different.StateRoot = Keccak.Compute("another verified state");
        different.ExtraData = [0x42];
        different.Hash = different.CalculateHash();
        peers.Headers[new Hash256(different.Hash!.ValueHash256)] = different;
        VerifiedHead next = new(3, different.Number, different.Hash, different.StateRoot!);

        BlockHeader second = await peers.Transport.GetHeaderAsync(next, token);
        BlockHeader repeated = await peers.Transport.GetHeaderAsync(peers.Head, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Hash, Is.EqualTo(next.BlockHash));
            Assert.That(second.StateRoot, Is.EqualTo(next.StateRoot));
            Assert.That(second.Number, Is.EqualTo(next.Number));
            Assert.That(repeated.Hash, Is.EqualTo(first.Hash));
            Assert.That(repeated, Is.Not.SameAs(first));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 2 }));
        }
    }

    private static IEnumerable<string> HeaderHashFields => typeof(BlockHeader).GetProperties()
        .Where(property => property.PropertyType == typeof(Hash256) && property.CanWrite).Select(property => property.Name);

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_headers_detach_every_mutable_hash_field([ValueSource(nameof(HeaderHashFields))] string field, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        PropertyInfo property = typeof(BlockHeader).GetProperty(field)!;
        BlockHeader original = peers.Header.Clone();
        if (field != nameof(BlockHeader.Hash)) property.SetValue(original, Keccak.Compute("isolated header " + field));
        original.Hash = original.CalculateHash();
        Hash256 requested = new(original.Hash.ValueHash256);
        peers.Headers[new Hash256(requested.ValueHash256)] = original;
        byte[] expected = ((Hash256)property.GetValue(original)!).BytesToArray();
        BlockHeader first = await peers.Transport.GetHeaderByHashAsync(requested, token);
        Assert.That(first, Is.Not.SameAs(original));

        ((Hash256)property.GetValue(original)!).Bytes[0] ^= 0xff;
        ((Hash256)property.GetValue(first)!).Bytes[1] ^= 0xff;
        BlockHeader repeated = await peers.Transport.GetHeaderByHashAsync(requested, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((Hash256)property.GetValue(repeated)!).BytesToArray(), Is.EqualTo(expected));
            Assert.That(repeated.Hash, Is.EqualTo(requested));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_cache_keys_are_private_to_callers_and_peers([Values] bool mutatePeerArgument, CancellationToken token)
    {
        ExecutionPeers peers = new(2);
        using CancellationTokenSource observing = CancellationTokenSource.CreateLinkedTokenSource(token);
        Hash256 expected = new(peers.Header.Hash!.ValueHash256);
        Hash256 caller = new(expected.ValueHash256);
        peers.Ordered[0].BeforeResponse = (_, _) =>
        {
            if (!mutatePeerArgument) caller.Bytes[0] ^= 0xff;
            return Task.CompletedTask;
        };
        if (mutatePeerArgument) peers.Ordered[0].HeaderTransform = (wireHash, header) => { wireHash.Bytes[0] ^= 0xff; return header; };
        Task<BlockHeader> request = peers.Transport.GetHeaderByHashAsync(caller, token);
        Task<ExecutionPeer>? unexpected = null;
        try
        {
            Assert.That(await peers.Started.Reader.ReadAsync(token), Is.SameAs(peers.Ordered[0]));
            unexpected = peers.Started.Reader.ReadAsync(observing.Token).AsTask();
            Assert.That(await Task.WhenAny(request, unexpected), Is.SameAs(request), "mutation must not redirect the private content key or cause a retry");
            BlockHeader completed = await request;
            BlockHeader repeated = await peers.Transport.GetHeaderByHashAsync(expected, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed.Hash, Is.EqualTo(expected));
                Assert.That(repeated.Hash, Is.EqualTo(expected));
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 0 }));
            }
        }
        finally
        {
            observing.Cancel();
            if (unexpected is not null) await ((Task)unexpected).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await peers.DisposeAsync();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_header_still_binds_the_callers_current_head_hash(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, cancellation) => release.Task.WaitAsync(cancellation);
        VerifiedHead head = peers.Head with { BlockHash = new Hash256(peers.Head.BlockHash.ValueHash256) };
        Task<BlockHeader> request = peers.Transport.GetHeaderAsync(head, token);
        try
        {
            await peers.Started.Reader.ReadAsync(token);
            head.BlockHash.Bytes[0] ^= 0xff;
            release.SetResult();
            RpcException error = (await Assert.ThrowsAsync<RpcException>(async () => await request))!;
            BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(peers.Header.Hash!, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.Code, Is.EqualTo(-32000));
                Assert.That(retained.Hash, Is.EqualTo(peers.Header.Hash));
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_cache_does_not_retain_failed_fetches([Values] bool wrongHash, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        peers.Ordered[0].InvalidData = wrongHash;
        peers.Ordered[0].BeforeResponse = (_, _) =>
        {
            // Expire the deadline before the retry delay is scheduled: a retry loop woken mid-advance
            // would otherwise see the 15 s cooldown elapsed before the 30 s deadline cancels it.
            peers.Clock.BeforeNextTimer = () => peers.Clock.Advance(TimeSpan.FromSeconds(30));
            return wrongHash ? Task.CompletedTask : Task.FromException(new IOException("Unavailable header."));
        };
        Hash256 hash = new(peers.Header.Hash!.ValueHash256);
        Task<BlockHeader> failed = peers.Transport.GetHeaderByHashAsync(hash, token);
        Assert.That(async () => await failed, Throws.TypeOf<RpcException>());
        peers.Ordered[0].InvalidData = false;
        peers.Ordered[0].BeforeResponse = null;
        peers.Clock.Advance(TimeSpan.FromSeconds(30));

        BlockHeader retried = await peers.Transport.GetHeaderByHashAsync(hash, token);
        BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(hash, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retried.Hash, Is.EqualTo(hash));
            Assert.That(retained.Hash, Is.EqualTo(hash));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 2 }));
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Consensus_header_lookup_retries_after_execution_recovers([Values] bool noPeers, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        ExecutionPeer peer = peers.Ordered[0];
        Hash256 hash = peers.Header.Hash!;
        if (noPeers) peers.Pool.RemovePeer(peer.SyncPeer);
        else peer.BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.InfiniteTimeSpan, cancellation);

        Task<BlockHeader> stalled = peers.Transport.GetConsensusHeaderAsync(hash, token);
        if (!noPeers) await peers.Started.Reader.ReadAsync(token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.That(stalled.IsCompleted, Is.False);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(async () => await stalled.WaitAsync(token), Throws.TypeOf<ExecutionDataUnavailableException>());

        if (noPeers) peers.Pool.AddPeer(peer.SyncPeer);
        else peer.BeforeResponse = null;
        BlockHeader recovered = await peers.Transport.GetConsensusHeaderAsync(hash, token);
        BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(hash, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.Hash, Is.EqualTo(hash));
            Assert.That(retained.Hash, Is.EqualTo(hash));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { noPeers ? 1 : 2 }));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Consensus_header_lookup_can_finish_while_an_rpc_lookup_for_the_same_hash_is_stalled(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        ExecutionPeer peer = peers.Ordered[0];
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.BeforeResponse = (_, cancellation) => release.Task.WaitAsync(cancellation);
        Hash256 hash = peers.Header.Hash!;
        Task<BlockHeader> stalled = peers.Transport.GetHeaderByHashAsync(hash, token);
        try
        {
            await peers.Started.Reader.ReadAsync(token);
            peer.BeforeResponse = null;

            BlockHeader published = await peers.Transport.GetConsensusHeaderAsync(hash, token);
            BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(hash, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(published.Hash, Is.EqualTo(hash));
                Assert.That(retained.Hash, Is.EqualTo(hash));
                Assert.That(stalled.IsCompleted, Is.False);
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 2 }));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)stalled).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Consensus_headers_can_be_fetched_with_full_rpc_slots_and_a_stalled_consensus_lookup(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, chainLength: 6);
        ExecutionPeer peer = peers.Ordered[0];
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.BeforeResponse = (_, stopping) => release.Task.WaitAsync(stopping);

        Task<BlockHeader>[] rpc = peers.Chain.Take(4)
            .Select(header => peers.Transport.GetHeaderByHashAsync(header.Hash!, token)).ToArray();
        Task<BlockHeader> finalized = peers.Transport.GetConsensusHeaderAsync(peers.Chain[^2].Hash!, token);
        try
        {
            for (int i = 0; i < rpc.Length + 1; i++) await peers.Started.Reader.ReadAsync(token);
            peer.BeforeResponse = null;

            BlockHeader optimistic = await peers.Transport.GetConsensusHeaderAsync(peers.Header.Hash!, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(optimistic.Hash, Is.EqualTo(peers.Header.Hash));
                Assert.That(rpc.All(static request => !request.IsCompleted), Is.True);
                Assert.That(finalized.IsCompleted, Is.False);
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 6 }));
            }
        }
        finally
        {
            release.TrySetResult();
            Task pending = Task.WhenAll(rpc.Append(finalized));
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Consensus_header_lookup_retries_with_the_next_supplier_after_two_stalled_peers(CancellationToken token)
    {
        await using ExecutionPeers peers = new(3);
        foreach (ExecutionPeer peer in peers.Ordered.Take(2))
            peer.BeforeResponse = static (_, stopping) => Task.Delay(Timeout.Infinite, stopping);
        Hash256 hash = peers.Header.Hash!;

        Task<BlockHeader> stalled = peers.Transport.GetConsensusHeaderAsync(hash, token);
        await peers.Started.Reader.ReadAsync(token);
        await peers.Started.Reader.ReadAsync(token);
        Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 1, 0 }));

        peers.Clock.Advance(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<ExecutionDataUnavailableException>(async () => await stalled.WaitAsync(token));

        BlockHeader recovered = await peers.Transport.GetConsensusHeaderAsync(hash, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.Hash, Is.EqualTo(hash));
            Assert.That(peers.Counts(AllocationContexts.Headers)[2], Is.EqualTo(1));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Consensus_header_lookup_shares_work_and_isolates_caller_cancellation([Values] bool cancelFirst,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource firstCaller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, stopping) => release.Task.WaitAsync(stopping);
        Hash256 hash = peers.Header.Hash!;

        Task<BlockHeader> first = peers.Transport.GetConsensusHeaderAsync(hash, firstCaller.Token);
        await peers.Started.Reader.ReadAsync(token);
        Task<BlockHeader> second = peers.Transport.GetConsensusHeaderAsync(hash, token);
        if (cancelFirst)
        {
            await firstCaller.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        }
        release.SetResult();

        BlockHeader published = await second;
        BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(hash, token);
        using (Assert.EnterMultipleScope())
        {
            if (!cancelFirst)
            {
                BlockHeader alsoPublished = await first;
                Assert.That(alsoPublished.Hash, Is.EqualTo(hash));
                Assert.That(alsoPublished, Is.Not.SameAs(published));
            }
            Assert.That(published.Hash, Is.EqualTo(hash));
            Assert.That(retained.Hash, Is.EqualTo(hash));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_cache_preserves_values_without_RLP_roundtrip([Values] bool explicitZeroBaseFee, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BlockHeader original = peers.Header.Clone();
        if (explicitZeroBaseFee)
        {
            original.BaseFeePerGas = 1;
            original.WithdrawalsRoot = null;
            original.BlockAccessListHash = null;
            byte[] wire = new HeaderDecoder().Encode(original);
            wire[^1] = 0x80;
            original = new HeaderDecoder(peers.Transport.SpecProvider).DecodeCompleteNotNull(wire);
            Assert.That(original.CalculateHash(), Is.Not.EqualTo(original.Hash), "the existing wire hash must survive a nonrepresentable RLP roundtrip");
        }
        else
        {
            original.ExtraData = new byte[4096];
            original.Hash = original.CalculateHash();
        }
        original.Author = new Address("0x1234567890123456789012345678901234567890");
        original.IsPostMerge = true;
        original.GasUsedPerDimension = (1, 2);
        Hash256 hash = new(original.Hash!.ValueHash256);
        peers.Headers[new Hash256(hash.ValueHash256)] = original;

        BlockHeader repeated = await peers.Transport.GetHeaderByHashAsync(hash, token);
        await peers.Transport.GetHeaderByHashAsync(hash, token);
        peers.Transport.UpdateHead(new(2, original.Number, hash, original.StateRoot!), original.Timestamp);
        ISyncServer server = Services(peers.Transport).Resolve<ISyncServer>();
        using IOwnedReadOnlyList<byte> advertised = server.FindHeadersRlp(hash, 1, 0, false);

        using (Assert.EnterMultipleScope())
        {
            if (explicitZeroBaseFee) Assert.That(advertised, Is.Empty);
            else Assert.That(Keccak.Compute(advertised.AsSpan()), Is.EqualTo(hash));
            Assert.That(repeated.Hash, Is.EqualTo(hash));
            Assert.That(repeated.BaseFeePerGas, Is.EqualTo(original.BaseFeePerGas));
            Assert.That(repeated.WithdrawalsRoot, Is.EqualTo(original.WithdrawalsRoot));
            Assert.That(repeated.Author, Is.EqualTo(original.Author));
            Assert.That(repeated.IsPostMerge, Is.True);
            Assert.That(repeated.GasUsedPerDimension, Is.EqualTo(original.GasUsedPerDimension));
            Assert.That(repeated.ExtraData, Is.EqualTo(original.ExtraData));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_cache_is_closed_after_transport_disposal(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        Hash256 hash = new(peers.Header.Hash!.ValueHash256);
        await peers.Transport.GetHeaderByHashAsync(hash, token);
        await peers.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await peers.Transport.GetHeaderByHashAsync(hash, token));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task History_short_prefixes_complete_without_discarding_progress(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BlockHeader[] chain = HistoryChain(700);
        BlockHeader anchor = chain[600];
        ExecutionPeer peer = peers.Ordered[0];
        peer.SyncPeer.HeadNumber = 600;
        peer.SyncPeer.HeadHash = anchor.Hash!;
        peer.SyncPeer.Configure().GetHeadBlockHeader(Arg.Is<Hash256?>(hash => hash == anchor.Hash), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BlockHeader?>(anchor));
        int pageRequests = 0;
        peer.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ulong number = call.ArgAt<ulong>(0);
                int count = Math.Min(17, call.ArgAt<int>(1));
                Interlocked.Increment(ref pageRequests);
                BlockHeader[] headers = chain.AsSpan(checked((int)number), count).ToArray();
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(new TrackedResponse<BlockHeader>(headers,
                    () => Interlocked.Increment(ref peer.ResponsesDisposed)));
            });
        VerifiedHead finalized = new(600, anchor.Number, anchor.Hash!, anchor.StateRoot!);
        BlockHeader[] result = await peers.Transport.GetLogHeadersAsync(finalized, finalized, 100, 598, token);
        HistoryProgress progress = peers.Transport.LogHistoryProgress;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Has.Length.EqualTo(499));
            Assert.That(result.Select(header => (header.Number, header.Hash, header.ParentHash, header.StateRoot)),
                Is.EqualTo(chain.Skip(100).Take(499)
                    .Select(header => (header.Number, header.Hash, header.ParentHash, header.StateRoot))));
            Assert.That(pageRequests, Is.GreaterThan(0));
            Assert.That(peer.ResponsesDisposed, Is.EqualTo(pageRequests));
            Assert.That(progress.FirstVerifiedBlock, Is.EqualTo(100));
            Assert.That(progress.LastVerifiedBlock, Is.EqualTo(600));
            Assert.That(progress.Error, Is.Null);
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Pool.AllPeers.Select(info => info.SleepingContexts), Is.EqualTo(new[] { AllocationContexts.None }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_history_page_consumes_legal_prefixes_within_its_production_deadline(
        [Values(0, 400, 1300)] int responseDelayMs, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10), peers.Clock);
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using CancellationTokenSource reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        BlockHeader[] chain = HistoryChain(600);
        ExecutionPeer peer = peers.Ordered[0];
        Channel<long> responseDelays = Channel.CreateUnbounded<long>();
        int responses = 0;
        peer.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                ulong number = call.ArgAt<ulong>(0);
                int count = Math.Min(17, call.ArgAt<int>(1));
                TimeSpan responseDelay = TimeSpan.FromMilliseconds(responseDelayMs);
                long due = peers.Clock.GetTimestamp() + responseDelay.Ticks;
                Task delay = Task.Delay(responseDelay, peers.Clock, call.ArgAt<CancellationToken>(3));
                responseDelays.Writer.TryWrite(due);
                await delay;
                Interlocked.Increment(ref responses);
                return (IOwnedReadOnlyList<BlockHeader>?)new TrackedResponse<BlockHeader>(
                    chain.AsSpan(checked((int)number), count).ToArray(), () => Interlocked.Increment(ref peer.ResponsesDisposed));
            });
        Task<BlockHeader[]> query = ExecutionPeerTransport.ReadLogHeaderPageAsync(peer.SyncPeer, chain[599], 128, request.Token);
        Task<long>? pending = null;
        try
        {
            while (!query.IsCompleted)
            {
                pending = responseDelays.Reader.ReadAsync(reading.Token).AsTask();
                if (ReferenceEquals(await Task.WhenAny(query, pending), query)) break;
                long due = await pending;
                pending = null;
                long remaining = due - peers.Clock.GetTimestamp();
                if (remaining > 0) peers.Clock.Advance(TimeSpan.FromTicks(remaining));
            }
            if (responseDelayMs == 1300)
            {
                await Assert.ThrowsAsync<TaskCanceledException>(async () => await query);
                Assert.That(timeout.IsCancellationRequested, Is.True);
            }
            else
            {
                Assert.That((await query).Select(header => header.Hash),
                    Is.EqualTo(chain.Skip(471).Take(128).Select(header => header.Hash)));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(peers.Clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromMilliseconds(responseDelayMs * 8).Ticks));
                    Assert.That(timeout.IsCancellationRequested, Is.False);
                }
            }
            Assert.That(peer.ResponsesDisposed, Is.EqualTo(responses));
        }
        finally
        {
            reading.Cancel();
            request.Cancel();
            if (pending is not null) await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)query).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Speculative_history_pages_defer_credit_and_retry_noncanonical_data(
        [Values] bool forked, [Values] bool reconnect, [Values(128, 512)] int groupCount, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        BlockHeader[] canonical = HistoryChain(700);
        BlockHeader[] other = HistoryChain(700, 1);
        bool speculative = true;
        ServeHistoryPages(peers, peer => forked && ReferenceEquals(peer, peers.Ordered[0]) && speculative ? other : canonical);
        FinalizedHeaderHistory.PageRequest[] group = BeginHistoryPages(peers, 600, groupCount, token);
        FinalizedHeaderHistory.PageRequest pending = group[0];
        await Task.WhenAll(group.Select(page => page.Fetch));
        speculative = false;
        PeerInfo original = peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers).ContainsKey(AllocationContexts.Headers), Is.False);
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 0 }));
        }
        if (reconnect)
        {
            peers.Pool.RemovePeer(peers.Ordered[0].SyncPeer);
            peers.Pool.AddPeer(peers.Ordered[0].SyncPeer);
            Assert.That(peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node), Is.Not.SameAs(original));
        }
        peers.Clock.Advance(TimeSpan.FromSeconds(31));
        BlockHeader[] result = await pending.Authenticate(canonical[600], token);
        PreferredHistoryPeers(peers).TryGetValue(AllocationContexts.Headers, out PeerInfo? preferred);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Select(header => header.Hash), Is.EqualTo(canonical.Skip(472).Take(128).Select(header => header.Hash)));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Ordered.Sum(peer => peer.ResponsesDisposed), Is.EqualTo(forked ? 2 : 1));
            if (reconnect && !forked)
                Assert.That(preferred, Is.Null);
            else if (reconnect)
            {
                Assert.That(peers.Pool.AllPeers.Any(info => ReferenceEquals(info, preferred)), Is.True);
                Assert.That(preferred, Is.Not.SameAs(original));
            }
            else if (forked)
                Assert.That(peers.Pool.InitializedPeers.Contains(preferred!), Is.True);
            else
                Assert.That(preferred, Is.SameAs(original));
        }
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.SyncPeer.DidNotReceive().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Speculative_history_admission_leaves_the_header_lane_available(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        BlockHeader[] chain = HistoryChain(1200);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<ulong> started = Channel.CreateUnbounded<ulong>();
        int requests = 0;
        peers.Ordered[0].SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                ulong first = call.ArgAt<ulong>(0);
                Interlocked.Increment(ref requests);
                started.Writer.TryWrite(first);
                await release.Task.WaitAsync(call.ArgAt<CancellationToken>(3));
                return (IOwnedReadOnlyList<BlockHeader>?)new TrackedResponse<BlockHeader>(
                    chain.AsSpan(checked((int)first), call.ArgAt<int>(1)).ToArray(),
                    () => Interlocked.Increment(ref peers.Ordered[0].ResponsesDisposed));
            });
        FinalizedHeaderHistory.PageRequest[] pending = [
            BeginHistoryPages(peers, 1000, 128, stopping.Token)[0],
            BeginHistoryPages(peers, 872, 128, stopping.Token)[0],
            BeginHistoryPages(peers, 744, 128, stopping.Token)[0],
            BeginHistoryPages(peers, 616, 128, stopping.Token)[0],
        ];
        try
        {
            for (int i = 0; i < 3; i++) await started.Reader.ReadAsync(token);
            SemaphoreSlim bulk = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_executionBulkRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            SemaphoreSlim all = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_executionDataRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(3));
                Assert.That(bulk.CurrentCount, Is.Zero);
                Assert.That(all.CurrentCount, Is.EqualTo(1));
            }
            Assert.That((await peers.Transport.GetHeaderByHashAsync(peers.Header.Hash!, token)).Hash, Is.EqualTo(peers.Header.Hash));
        }
        finally
        {
            stopping.Cancel();
            release.TrySetResult();
            await Task.WhenAll(pending.Select(page => page.Fetch)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Leading_history_hands_off_unadmitted_speculation_without_releasing_bulk_work([Values(128, 512)] int groupCount, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (context, cancellation) => context == AllocationContexts.Bodies
            ? release.Task.WaitAsync(cancellation) : Task.CompletedTask;
        Task[] bulk = Enumerable.Range(1, 3).Select(identity => peers.RequestPayload(AllocationContexts.Bodies, identity, stopping.Token)).ToArray();
        FinalizedHeaderHistory.PageRequest[]? group = null;
        FinalizedHeaderHistory.PageRequest? pending = null;
        try
        {
            for (int i = 0; i < 3; i++) await peers.Started.Reader.ReadAsync(token);
            BlockHeader[] chain = HistoryChain(700);
            int requests = 0;
            peers.Ordered[0].SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Interlocked.Increment(ref requests);
                    return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(new TrackedResponse<BlockHeader>(
                        chain.AsSpan(checked((int)call.ArgAt<ulong>(0)), call.ArgAt<int>(1)).ToArray(),
                        () => Interlocked.Increment(ref peers.Ordered[0].ResponsesDisposed)));
                });
            group = BeginHistoryPages(peers, 600, groupCount, stopping.Token);
            pending = group[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.Zero);
                Assert.That(pending.Value.Fetch.IsCompleted, Is.False);
                Assert.That(bulk, Is.All.Matches<Task>(task => task is { IsCompleted: false }));
            }
            BlockHeader[] result = await pending.Value.Authenticate(chain[600], token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Select(header => header.Hash), Is.EqualTo(chain.Skip(472).Take(128).Select(header => header.Hash)));
                Assert.That(requests, Is.EqualTo(1));
                Assert.That(pending.Value.Fetch.IsCanceled, Is.True);
                Assert.That(bulk, Is.All.Matches<Task>(task => task is { IsCompleted: false }));
                Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
                Assert.That(peers.Pool.AllPeers.Single().SleepingContexts, Is.EqualTo(AllocationContexts.None));
            }
        }
        finally
        {
            stopping.Cancel();
            release.TrySetResult();
            if (group is not null) await Task.WhenAll(group.Select(page => page.Fetch)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(bulk).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Speculative_history_completion_keeps_an_eligible_preferred_peer(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        BlockHeader[] chain = HistoryChain(700);
        ServeHistoryPages(peers, _ => chain);
        FinalizedHeaderHistory.PageRequest pending = BeginHistoryPages(peers, 472, 128, token)[0];
        await pending.Fetch;
        await peers.Transport.GetHeaderByHashAsync(peers.Header.Hash!, token);
        PreferredHistoryPeers(peers).TryGetValue(AllocationContexts.Headers, out PeerInfo? preferred);
        Assert.That(preferred, Is.SameAs(peers.Pool.GetPeer(peers.Ordered[1].SyncPeer.Node)));
        await pending.Authenticate(chain[472], token);
        PreferredHistoryPeers(peers).TryGetValue(AllocationContexts.Headers, out PeerInfo? completedPreference);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedPreference, Is.SameAs(preferred));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Leading_history_handoff_returns_its_bulk_lease_while_waiting_for_a_global_slot([Values(128, 512)] int groupCount, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (context, cancellation) => context == AllocationContexts.Headers
            ? release.Task.WaitAsync(cancellation) : Task.CompletedTask;
        Task[] headers = Enumerable.Range(1, 4).Select(identity => peers.RequestPayload(AllocationContexts.Headers, identity, stopping.Token)).ToArray();
        FinalizedHeaderHistory.PageRequest[]? group = null;
        FinalizedHeaderHistory.PageRequest? pending = null;
        Task<BlockHeader[]>? leading = null;
        try
        {
            for (int i = 0; i < 4; i++) await peers.Started.Reader.ReadAsync(token);
            BlockHeader[] chain = HistoryChain(700);
            ServeHistoryPages(peers, _ => chain);
            SemaphoreSlim bulk = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_executionBulkRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            SemaphoreSlim all = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_executionDataRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            group = BeginHistoryPages(peers, 600, groupCount, stopping.Token);
            pending = group[0];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bulk.CurrentCount, Is.EqualTo(2));
                Assert.That(all.CurrentCount, Is.Zero);
            }
            leading = pending.Value.Authenticate(chain[600], stopping.Token);
            Assert.That(async () => await pending.Value.Fetch, Throws.InstanceOf<OperationCanceledException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bulk.CurrentCount, Is.EqualTo(3), "The canceled speculative admission must return its one bulk lease.");
                Assert.That(all.CurrentCount, Is.Zero);
                Assert.That(headers, Is.All.Matches<Task>(task => task is { IsCompleted: false }));
                Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            }
            release.TrySetResult();
            await Task.WhenAll(headers);
            BlockHeader[] result = await leading;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Select(header => header.Hash), Is.EqualTo(chain.Skip(472).Take(128).Select(header => header.Hash)));
                Assert.That(bulk.CurrentCount, Is.EqualTo(3));
                Assert.That(all.CurrentCount, Is.EqualTo(4));
            }
        }
        finally
        {
            stopping.Cancel();
            release.TrySetResult();
            if (group is not null) await Task.WhenAll(group.Select(page => page.Fetch)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (leading is not null) await ((Task)leading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(headers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Grouped_short_probes_keep_same_supplier_prefixes_and_independent_page_budgets(
        [Values(17, 128, 192, 511)] int prefixCount, [Values] bool reconnect, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BlockHeader[] canonical = HistoryChain(1500);
        BlockHeader[] other = HistoryChain(1500, 1);
        ExecutionPeer peer = peers.Ordered[0];
        PeerInfo original = peers.Pool.GetPeer(peer.SyncPeer.Node)!;
        ConcurrentQueue<(ulong Number, int Count)> requests = new();
        peer.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ulong number = call.ArgAt<ulong>(0);
                int count = call.ArgAt<int>(1);
                requests.Enqueue((number, count));
                BlockHeader[] chain = canonical;
                if (count > 128)
                {
                    count = prefixCount;
                    if (reconnect)
                    {
                        chain = other;
                        peers.Pool.RemovePeer(peer.SyncPeer);
                        peers.Pool.AddPeer(peer.SyncPeer);
                    }
                }
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(new TrackedResponse<BlockHeader>(
                    chain.AsSpan(checked((int)number), count).ToArray(), () => Interlocked.Increment(ref peer.ResponsesDisposed)));
            });
        FinalizedHeaderHistory.PageRequest[] pages = BeginHistoryPages(peers, 1200, 512, token);
        await Task.WhenAll(pages.Select(page => page.Fetch));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers).ContainsKey(AllocationContexts.Headers), Is.False);
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
        for (int i = 0; i < pages.Length; i++)
        {
            BlockHeader[] result = await pages[i].Authenticate(canonical[1200 - i * 128], token);
            Assert.That(result.Select(header => header.Hash),
                Is.EqualTo(canonical.Skip(1072 - i * 128).Take(128).Select(header => header.Hash)));
        }
        (ulong Number, int Count)[] calls = requests.ToArray();
        SemaphoreSlim bulk = (SemaphoreSlim)typeof(ExecutionPeerTransport)
            .GetField("_executionBulkRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
        SemaphoreSlim all = (SemaphoreSlim)typeof(ExecutionPeerTransport)
            .GetField("_executionDataRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0], Is.EqualTo((688UL, 512)));
            Assert.That(requests.Skip(1).Select(request => request.Count), Is.All.LessThanOrEqualTo(128));
            Assert.That(requests.Skip(1).Sum(request => request.Count), Is.EqualTo(reconnect ? 512 : 512 - prefixCount));
            if (!reconnect)
                Assert.That(requests.Skip(1).Select(request => request.Number), Is.All.GreaterThanOrEqualTo(688UL + (ulong)prefixCount),
                    "No accepted prefix from the same supplier may be fetched again.");
            else
                Assert.That(peers.Pool.GetPeer(peer.SyncPeer.Node), Is.Not.SameAs(original));
            Assert.That(peer.ResponsesDisposed, Is.EqualTo(requests.Count));
            Assert.That(bulk.CurrentCount, Is.EqualTo(3));
            Assert.That(all.CurrentCount, Is.EqualTo(4));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Pool.AllPeers.Single().SleepingContexts, Is.EqualTo(AllocationContexts.None));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_admitted_group_is_shared_when_its_first_page_becomes_leading([Values(499, 512)] int groupCount, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        BlockHeader[] chain = HistoryChain(1500);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        peers.Ordered[0].SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                Interlocked.Increment(ref requests);
                started.TrySetResult();
                await release.Task.WaitAsync(call.ArgAt<CancellationToken>(3));
                return (IOwnedReadOnlyList<BlockHeader>?)new TrackedResponse<BlockHeader>(
                    chain.AsSpan(checked((int)call.ArgAt<ulong>(0)), call.ArgAt<int>(1)).ToArray(),
                    () => Interlocked.Increment(ref peers.Ordered[0].ResponsesDisposed));
            });
        FinalizedHeaderHistory.PageRequest[] pages = BeginHistoryPages(peers, 1200, groupCount, stopping.Token);
        Task<BlockHeader[]>? leading = null;
        try
        {
            await started.Task.WaitAsync(token);
            leading = pages[0].Authenticate(chain[1200], stopping.Token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(1));
                Assert.That(pages.Select(page => page.Fetch), Is.All.Matches<Task>(task => task is { IsCompleted: false }));
                Assert.That(leading.IsCompleted, Is.False);
            }
            release.TrySetResult();
            BlockHeader[] first = await leading;
            for (int i = 0; i < pages.Length; i++)
            {
                int count = Math.Min(128, groupCount - i * 128);
                int number = 1200 - i * 128;
                BlockHeader[] result = i == 0 ? first : await pages[i].Authenticate(chain[number], token);
                Assert.That(result.Select(header => header.Hash), Is.EqualTo(chain.Skip(number - count).Take(count).Select(header => header.Hash)));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(1), "An admitted group must not be duplicated by a leading-page retry.");
                Assert.That(peers.Counts(AllocationContexts.Headers)[1], Is.Zero);
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
                Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            }
        }
        finally
        {
            stopping.Cancel();
            release.TrySetResult();
            await Task.WhenAll(pages.Select(page => page.Fetch)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (leading is not null) await ((Task)leading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task History_shutdown_joins_shared_group_and_child_tasks_before_disposal(CancellationToken token)
    {
        Nethermind.Logging.InterfaceLogger sink = Substitute.For<Nethermind.Logging.InterfaceLogger>();
        sink.IsWarn.Returns(true);
        Nethermind.Logging.ILogManager logs = Substitute.For<Nethermind.Logging.ILogManager>();
        Nethermind.Logging.ILogger logger = new(sink);
        logs.GetClassLogger<ExecutionPeerTransport>().Returns(logger);
        ExecutionPeers peers = new(1, logs: logs);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        BlockHeader[] chain = HistoryChain(2200);
        BlockHeader anchor = chain[2000];
        ExecutionPeer peer = peers.Ordered[0];
        peer.SyncPeer.HeadNumber = anchor.Number;
        peer.SyncPeer.HeadHash = anchor.Hash!;
        peer.SyncPeer.Configure().GetHeadBlockHeader(Arg.Is<Hash256?>(hash => hash == anchor.Hash), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<BlockHeader?>(anchor));
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        int cancellations = 0;
        peer.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                if (call.ArgAt<int>(1) > 128)
                {
                    if (Interlocked.Increment(ref starts) == 3) started.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, call.ArgAt<CancellationToken>(3)); }
                    finally
                    {
                        if (Interlocked.Increment(ref cancellations) == 3) cancelled.TrySetResult();
                        await drain.Task;
                    }
                }
                return (IOwnedReadOnlyList<BlockHeader>?)new TrackedResponse<BlockHeader>(
                    chain.AsSpan(checked((int)call.ArgAt<ulong>(0)), call.ArgAt<int>(1)).ToArray(),
                    () => Interlocked.Increment(ref peer.ResponsesDisposed));
            });
        VerifiedHead finalized = new(2000, anchor.Number, anchor.Hash!, anchor.StateRoot!);
        Task<BlockHeader[]> query = peers.Transport.GetLogHeadersAsync(finalized, finalized, 100, 598, caller.Token);
        Task? disposing = null;
        try
        {
            await started.Task.WaitAsync(token);
            caller.Cancel();
            Assert.That(async () => await query, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(cancellations, Is.Zero, "Caller cancellation must not abandon background history coverage.");
            disposing = peers.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(token);
            Assert.That(disposing.IsCompleted, Is.False, "Disposal must wait for all shared probes and their children to unwind.");
            drain.TrySetResult();
            await disposing;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(starts, Is.EqualTo(3));
                Assert.That(cancellations, Is.EqualTo(3));
                Assert.That(peer.ResponsesDisposed, Is.EqualTo(1));
                Assert.That(peers.Transport.LogHistoryProgress.IsBackfilling, Is.False);
                Assert.That(peers.Transport.LogHistoryProgress.Error, Is.Null);
                sink.DidNotReceive().Warn(Arg.Is<string>(message => message.StartsWith("Log header backfill", StringComparison.Ordinal)
                    || message.StartsWith("Unable to authenticate the requested log header history", StringComparison.Ordinal)));
            }
        }
        finally
        {
            caller.Cancel();
            drain.TrySetResult();
            if (disposing is not null) await disposing;
            else await peers.DisposeAsync();
            await ((Task)query).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static void ServeHistoryPages(ExecutionPeers peers, Func<ExecutionPeer, BlockHeader[]> headers)
    {
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    peer.Calls.AddOrUpdate(AllocationContexts.Headers, 1, static (_, count) => count + 1);
                    BlockHeader[] chain = headers(peer);
                    return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(new TrackedResponse<BlockHeader>(
                        chain.AsSpan(checked((int)call.ArgAt<ulong>(0)), call.ArgAt<int>(1)).ToArray(),
                        () => Interlocked.Increment(ref peer.ResponsesDisposed)));
                });
    }

    private static FinalizedHeaderHistory.PageRequest[] BeginHistoryPages(ExecutionPeers peers, ulong number, int count,
        CancellationToken token) => (FinalizedHeaderHistory.PageRequest[])typeof(ExecutionPeerTransport)
        .GetMethod("BeginLogHeaderPages", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(peers.Transport, [number, count, token])!;

    private static ConcurrentDictionary<AllocationContexts, PeerInfo> PreferredHistoryPeers(ExecutionPeers peers) =>
        (ConcurrentDictionary<AllocationContexts, PeerInfo>)typeof(ExecutionPeerTransport)
            .GetField("_preferredPeers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;

    private static MemoryCache HistoryCooldowns(ExecutionPeers peers) => (MemoryCache)typeof(ExecutionPeerTransport)
        .GetField("_peerCooldowns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;

    private static BlockHeader[] HistoryChain(int last, byte branch = 0)
    {
        BlockHeader[] headers = new BlockHeader[last + 1];
        for (int i = 0; i < headers.Length; i++)
        {
            BlockHeader header = EmptyHeader();
            header.Number = (ulong)i;
            header.ParentHash = i == 0 ? Keccak.Zero : headers[i - 1].Hash!;
            header.StateRoot = Keccak.EmptyTreeHash;
            header.Bloom = Bloom.Empty;
            if (branch != 0) header.ExtraData = [branch];
            header.Hash = header.CalculateHash();
            headers[i] = header;
        }
        return headers;
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_state_downloads_are_shared_without_sharing_caller_cancellation(
        [Values(0, 1, 2)] int operation, [Values] bool cancelLeader, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        using CancellationTokenSource leader = CancellationTokenSource.CreateLinkedTokenSource(token);
        using CancellationTokenSource follower = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken ownerToken = default;
        peers.Ordered[0].BeforeResponse = (_, cancellation) =>
        {
            ownerToken = cancellation;
            return release.Task.WaitAsync(cancellation);
        };
        Task first = peers.RequestSnap(operation, leader.Token);
        await peers.Started.Reader.ReadAsync(token);
        Task second = peers.RequestSnap(operation, follower.Token);
        try
        {
            (cancelLeader ? leader : follower).Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await (cancelLeader ? first : second));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ownerToken.IsCancellationRequested, Is.False);
                Assert.That((cancelLeader ? second : first).IsCompleted, Is.False);
                Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1 }));
            }
            release.SetResult();
            await (cancelLeader ? second : first);
            await peers.RequestSnap(operation, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1 }));
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_code_does_not_share_peer_or_caller_buffers(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        byte[] expected = peers.SnapCode.ToArray();
        byte[] first = await peers.Transport.GetCodeAsync(peers.SnapAccount, token);
        first[0] ^= 0xff;
        peers.SnapCode[1] ^= 0xff;

        byte[] second = await peers.Transport.GetCodeAsync(peers.SnapAccount, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.EqualTo(expected));
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second, Is.Not.SameAs(peers.SnapCode));
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task State_cache_values_are_isolated_by_authenticated_commitment([Values(0, 1, 2)] int operation, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        async Task<object> Read(VerifiedHead head, Account account) => operation switch
        {
            0 => await peers.Transport.GetAccountAsync(head, ExecutionPeers.SnapAddress, token),
            1 => await peers.Transport.GetStorageAsync(head, ExecutionPeers.SnapAddress, account, 1, token),
            2 => await peers.Transport.GetCodeAsync(account, token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        VerifiedHead previousHead = peers.SnapHead;
        Account previousAccount = peers.SnapAccount;
        object previous = await Read(previousHead, previousAccount);
        VerifiedHead nextHead = previousHead with { Slot = 3, Number = previousHead.Number + 1, BlockHash = Keccak.Compute("next verified header") };
        object unchanged = await Read(nextHead, previousAccount);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unchanged, Is.EqualTo(previous));
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1 }), "unchanged commitments remain reusable at a new head");
        }
        peers.SetSnapState(43, 124, [0x60, 0x02, 0x60, 0x00, 0x55]);

        object current = await Read(peers.SnapHead, peers.SnapAccount);
        object retained = await Read(previousHead, previousAccount);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(current, Is.Not.EqualTo(previous));
            Assert.That(retained, Is.EqualTo(previous));
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 2 }));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(2));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_omitted_existing_account_cannot_poison_the_state_cache_or_hosted_snapshot(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        Account expected = new(7, 123);
        ValueHash256 requested = ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes);
        ValueHash256 returned = requested.IncrementPath().IncrementPath();
        (Hash256 root, byte[][] proof) = SnapProofTests.OmittedKeyProof(requested, returned,
            AccountDecoder.Instance.Encode(expected), existing: true);
        peers.Header.StateRoot = root;
        peers.Header.Hash = peers.Header.CalculateHash();
        VerifiedHead head = peers.SnapHead;
        int[] requests = new int[2];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetAccountRange(Arg.Any<AccountRange>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref requests[supplier]);
                return Task.FromResult(new AccountsAndProofs
                {
                    PathAndAccounts = new ArrayPoolList<PathWithAccount>(1) { new(supplier == 0 ? returned : requested, expected.ToStruct()) },
                    Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(proof)),
                });
            });
        }
        using RpcBackend rpc = new(peers.Transport, () => head, 11155111);
        JsonElement parameters = JsonSerializer.SerializeToElement(new object[] { ExecutionPeers.SnapAddress.ToString(), "finalized" });
        object first = await rpc.InvokeAsync("eth_getBalance", parameters, token);
        int fetched = requests.Sum();
        object second = await rpc.InvokeAsync("eth_getBalance", parameters, token);
        HostedAccountState hosted = new([ExecutionPeers.SnapAddress], peers.Transport,
            (_, _, _, _) => throw new AssertionException("This account has no storage to download."),
            Nethermind.Logging.NullLogManager.Instance.GetClassLogger<HostedAccountState>());
        await hosted.RefreshAsync(head, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo("0x7b"));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(requests, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(requests.Sum(), Is.EqualTo(fetched));
            Assert.That(hosted.TryGetAccount(head, ExecutionPeers.SnapAddress, out Account retained), Is.True);
            Assert.That(retained, Is.EqualTo(expected));
            Assert.That(hosted.GetProgress(head).Single().Stage, Is.EqualTo("complete"));
        }
        peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        peers.Ordered[1].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_omitted_existing_slot_is_retried_and_only_the_authenticated_value_is_cached(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        UInt256 key = 1;
        ValueHash256 requested = ValueKeccak.Compute(key.ToBigEndian());
        ValueHash256 returned = requested.IncrementPath().IncrementPath();
        byte[] value = Rlp.Encode((UInt256)42);
        (Hash256 storageRoot, byte[][] proof) = SnapProofTests.OmittedKeyProof(requested, returned, value, existing: true);
        Account account = peers.SnapAccount.WithChangedStorageRoot(storageRoot);
        byte[] accountLeaf = ExecutionProofFixtures.Leaf(Keccak.Compute(ExecutionPeers.SnapAddress.Bytes), AccountDecoder.Instance.Encode(account));
        peers.Header.StateRoot = Keccak.Compute(accountLeaf);
        peers.Header.Hash = peers.Header.CalculateHash();
        VerifiedHead head = peers.SnapHead;
        int[] requests = new int[2];
        foreach (ExecutionPeer peer in peers.Ordered)
        {
            peer.SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetAccountRange(Arg.Any<AccountRange>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(new AccountsAndProofs
            {
                PathAndAccounts = new ArrayPoolList<PathWithAccount>(1) { new(ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes), account.ToStruct()) },
                Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>([accountLeaf])),
            }));
        }
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref requests[supplier]);
                return Task.FromResult(new SlotsAndProofs
                {
                    PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
                    { new ArrayPoolList<PathWithStorageSlot>(1) { new(supplier == 0 ? returned : requested, value) } },
                    Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(proof)),
                });
            });
        }
        using RpcBackend rpc = new(peers.Transport, () => head, 11155111);
        JsonElement parameters = JsonSerializer.SerializeToElement(new object[] { ExecutionPeers.SnapAddress.ToString(), "0x1", "finalized" });
        object first = await rpc.InvokeAsync("eth_getStorageAt", parameters, token);
        int fetched = requests.Sum();
        object second = await rpc.InvokeAsync("eth_getStorageAt", parameters, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo("0x" + new string('0', 62) + "2a"));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(requests, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(requests.Sum(), Is.EqualTo(fetched));
        }
        peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        peers.Ordered[1].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_use_authenticated_paths_and_copy_partial_responses(
        [Values(1, 2)] int responseCount, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        byte[][] nodes = [peers.StorageLeaf.ToArray(), peers.AccountLeaf.ToArray()];
        byte[][] expected = nodes.Select(node => node.ToArray()).ToArray();
        StorageTrieNodeRequest[] requests =
        [
            new(TreePath.Empty, Keccak.Compute(nodes[0])),
            new(TreePath.FromHexString("abc"), Keccak.Compute(nodes[1])),
        ];
        Hash256? root = null;
        byte[][]? paths = null;
        int groups = 0, disposed = 0;
        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
        snap!.GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            GetTrieNodesRequest request = call.ArgAt<GetTrieNodesRequest>(0);
            root = request.RootHash;
            groups = request.AccountAndStoragePaths.Count;
            paths = groups == 1 ? request.AccountAndStoragePaths[0].Group.Select(path => path.ToArray()).ToArray() : [];
            return Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new TrackedResponse<byte[]>(
                nodes.Reverse().Take(responseCount).ToArray(), () =>
                {
                    Interlocked.Increment(ref disposed);
                    foreach (byte[] node in nodes) Array.Fill(node, (byte)0xff);
                })));
        });

        IReadOnlyDictionary<Hash256, byte[]> result = await peers.Transport.GetStorageTrieNodesAsync(
            peers.SnapHead, ExecutionPeers.SnapAddress, requests, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root, Is.EqualTo(peers.SnapHead.StateRoot));
            Assert.That(groups, Is.EqualTo(1));
            Assert.That(paths, Is.EqualTo(new byte[][] { Keccak.Compute(ExecutionPeers.SnapAddress.Bytes).Bytes.ToArray(), [0x00], [0x1a, 0xbc] }));
            Assert.That(disposed, Is.EqualTo(1));
            Assert.That(result.Count, Is.EqualTo(responseCount));
        }
        foreach (byte[] node in expected.Reverse().Take(responseCount))
        {
            bool found = result.TryGetValue(Keccak.Compute(node), out byte[]? owned);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(owned, Is.EqualTo(node), "Returned nodes must outlive disposal of the peer-owned response.");
            }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_retry_empty_suppliers_without_cooling_them(
        [Values] bool allEmpty, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        StorageTrieNodeRequest[] requests = [new(TreePath.Empty, Keccak.Compute(peers.StorageLeaf))];
        int[] received = new int[2], disposed = new int[2];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref received[supplier]);
                return Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new TrackedResponse<byte[]>(
                    supplier == 0 || allEmpty ? [] : [peers.StorageLeaf],
                    () => Interlocked.Increment(ref disposed[supplier]))));
            });
        }
        if (allEmpty)
        {
            Assert.That(async () => await peers.Transport.GetStorageTrieNodesAsync(peers.SnapHead,
                ExecutionPeers.SnapAddress, requests, token), Throws.TypeOf<ExecutionDataUnavailableException>());
        }
        else
        {
            IReadOnlyDictionary<Hash256, byte[]> result = await peers.Transport.GetStorageTrieNodesAsync(
                peers.SnapHead, ExecutionPeers.SnapAddress, requests, token);
            Assert.That(result.TryGetValue(requests[0].Hash, out byte[]? node), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Count, Is.EqualTo(1));
                Assert.That(node, Is.EqualTo(peers.StorageLeaf));
                Assert.That(node, Is.Not.SameAs(peers.StorageLeaf));
            }
        }
        SemaphoreSlim capacity = (SemaphoreSlim)typeof(ExecutionPeerTransport)
            .GetField("_snapRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(disposed, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(capacity.CurrentCount, Is.EqualTo(8));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Pool.AllPeers.Select(peer => peer.SleepingContexts), Is.All.EqualTo(AllocationContexts.None));
        }
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_reject_invalid_responses_and_retry_an_honest_supplier(
        [Values("unknown", "duplicate", "empty", "oversized", "count")] string invalid, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        byte[][] nodes = [peers.StorageLeaf, peers.AccountLeaf];
        StorageTrieNodeRequest[] requests =
        [
            new(TreePath.Empty, Keccak.Compute(nodes[0])),
            new(TreePath.FromHexString("a"), Keccak.Compute(nodes[1])),
        ];
        byte[][] malformed = invalid switch
        {
            "unknown" => [[0xc0]],
            "duplicate" => [nodes[0], nodes[0]],
            "empty" => [[]],
            "oversized" => [new byte[ExecutionProofVerifier.MaxNodeBytes + 1]],
            "count" => Enumerable.Repeat(nodes[0], 257).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(invalid)),
        };
        int[] received = new int[2], disposed = new int[2];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref received[supplier]);
                return Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new TrackedResponse<byte[]>(
                    supplier == 0 ? malformed : nodes, () => Interlocked.Increment(ref disposed[supplier]))));
            });
        }

        IReadOnlyDictionary<Hash256, byte[]> result = await peers.Transport.GetStorageTrieNodesAsync(
            peers.SnapHead, ExecutionPeers.SnapAddress, requests, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(disposed, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(result.Keys, Is.EquivalentTo(requests.Select(request => request.Hash)));
        }
        foreach (byte[] node in nodes)
        {
            Assert.That(result.TryGetValue(Keccak.Compute(node), out byte[]? owned), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(owned, Is.EqualTo(node));
                Assert.That(owned, Is.Not.SameAs(node));
            }
        }
        peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        peers.Ordered[1].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_enforce_the_request_count_boundary(
        [Values(0, 256, 257)] int count, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        byte[][] nodes = Enumerable.Range(1, count).Select(index => ExecutionProofFixtures.Leaf(
            Keccak.Compute(((UInt256)(uint)index).ToBigEndian()), Rlp.Encode((UInt256)(uint)index))).ToArray();
        StorageTrieNodeRequest[] requests = nodes.Select((node, index) =>
            new StorageTrieNodeRequest(TreePath.FromHexString(index.ToString("x2")), Keccak.Compute(node))).ToArray();
        int received = 0, paths = 0, disposed = 0;
        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
        snap!.GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            received++;
            paths = call.ArgAt<GetTrieNodesRequest>(0).AccountAndStoragePaths[0].Group.Length;
            return Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new TrackedResponse<byte[]>(nodes, () => disposed++)));
        });
        if (count != 256)
        {
            Assert.That(async () => await peers.Transport.GetStorageTrieNodesAsync(peers.SnapHead,
                ExecutionPeers.SnapAddress, requests, token), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(received, Is.Zero);
            return;
        }

        IReadOnlyDictionary<Hash256, byte[]> result = await peers.Transport.GetStorageTrieNodesAsync(
            peers.SnapHead, ExecutionPeers.SnapAddress, requests, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(1));
            Assert.That(paths, Is.EqualTo(257));
            Assert.That(disposed, Is.EqualTo(1));
            Assert.That(result.Keys, Is.EquivalentTo(requests.Select(request => request.Hash)));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_require_a_snap1_supplier(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap2: true);
        StorageTrieNodeRequest[] requests = [new(TreePath.Empty, Keccak.Compute(peers.StorageLeaf))];

        Assert.That(async () => await peers.Transport.GetStorageTrieNodesAsync(peers.SnapHead,
            ExecutionPeers.SnapAddress, requests, token), Throws.TypeOf<NotSupportedException>());

        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
        await snap!.DidNotReceive().GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Storage_trie_node_requests_exclude_snap2_and_use_one_supplier(
        [Values] bool cancel, CancellationToken token)
    {
        await using ExecutionPeers peers = new(3, snap1: true);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int[] received = new int[3], disposed = new int[3];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.SnapProtocolVersion.Returns(supplier == 0 ? (byte)2 : (byte)1);
            snap.GetTrieNodes(Arg.Any<GetTrieNodesRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref received[supplier]);
                started.TrySetResult();
                await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
                return (IByteArrayList)new ByteArrayListAdapter(new TrackedResponse<byte[]>([peers.StorageLeaf],
                    () => Interlocked.Increment(ref disposed[supplier])));
            });
        }
        StorageTrieNodeRequest[] requests = [new(TreePath.Empty, Keccak.Compute(peers.StorageLeaf))];
        Task<IReadOnlyDictionary<Hash256, byte[]>> pending = peers.Transport.GetStorageTrieNodesAsync(
            peers.SnapHead, ExecutionPeers.SnapAddress, requests, caller.Token);
        try
        {
            await started.Task.WaitAsync(token);
            Assert.That(received, Is.EqualTo(new[] { 0, 1, 0 }), "snap2 lacks GetTrieNodes and bulk requests must not hedge the remaining snap1 suppliers.");
            if (cancel)
            {
                await caller.CancelAsync();
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(disposed, Is.EqualTo(new[] { 0, 0, 0 }));
                    Assert.That(peers.Pool.AllPeers.Select(peer => peer.SleepingContexts), Is.All.EqualTo(AllocationContexts.None));
                }
            }
            else
            {
                release.TrySetResult();
                IReadOnlyDictionary<Hash256, byte[]> result = await pending;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Keys, Is.EqualTo(new[] { requests[0].Hash }));
                    Assert.That(disposed, Is.EqualTo(new[] { 0, 1, 0 }));
                }
            }
        }
        finally
        {
            await caller.CancelAsync();
            release.TrySetResult();
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Hosted_snapshot_pages_leave_wallet_supplier_hedging_unchanged(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        using CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource backgroundStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource walletsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseBackground = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseWallets = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int[] backgroundRequests = new int[2];
        int walletRequests = 0;
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref backgroundRequests[supplier]);
                backgroundStarted.TrySetResult();
                await releaseBackground.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
                return peers.StorageSnapshotResponse(supplier);
            });
            peers.Ordered[i].BeforeResponse = async (_, cancellation) =>
            {
                if (Interlocked.Increment(ref walletRequests) == 2) walletsStarted.TrySetResult();
                await releaseWallets.Task.WaitAsync(cancellation);
            };
        }
        Task<HostedStorageSnapshot> download = peers.DownloadStorage(stopping.Token);
        Task<Account>? wallet = null;
        try
        {
            await backgroundStarted.Task.WaitAsync(token);
            Assert.That(backgroundRequests.Sum(), Is.EqualTo(1), "A background page must not occupy both suppliers.");
            wallet = peers.Transport.GetAccountAsync(peers.SnapHead, ExecutionPeers.SnapAddress, stopping.Token);
            await walletsStarted.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1, 1 }), "Wallet reads still race both suppliers while the background page is pending.");
                Assert.That(backgroundRequests.Sum(), Is.EqualTo(1));
                Assert.That(download.IsCompleted, Is.False);
            }
            releaseWallets.TrySetResult();
            Account account = await wallet;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(account, Is.EqualTo(peers.SnapAccount));
                Assert.That(download.IsCompleted, Is.False, "The wallet must complete before the background supplier is released.");
            }
            releaseBackground.TrySetResult();
            HostedStorageSnapshot storage = await download;
            AssertStorageSnapshot(storage, peers.SnapAccount.StorageRoot,
                new KeyValuePair<ValueHash256, UInt256>(ValueKeccak.Compute(((UInt256)1).ToBigEndian()), peers.SnapValue));
        }
        finally
        {
            await stopping.CancelAsync();
            releaseBackground.TrySetResult();
            releaseWallets.TrySetResult();
            await Task.WhenAll(download, (Task?)wallet ?? Task.CompletedTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Hosted_snapshot_retries_a_failed_supplier_without_duplicate_pages(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int[] requests = new int[2];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref requests[supplier]);
                if (supplier == 0)
                {
                    firstStarted.TrySetResult();
                    await failFirst.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
                    throw new IOException("The first supplier disconnected.");
                }
                return peers.StorageSnapshotResponse(supplier);
            });
        }
        Task<HostedStorageSnapshot> download = peers.DownloadStorage(token);
        try
        {
            await firstStarted.Task.WaitAsync(token);
            Assert.That(requests, Is.EqualTo(new[] { 1, 0 }), "The fallback supplier starts only after the first attempt fails.");
            failFirst.TrySetResult();
            HostedStorageSnapshot storage = await download;
            AssertStorageSnapshot(storage, peers.SnapAccount.StorageRoot,
                new KeyValuePair<ValueHash256, UInt256>(ValueKeccak.Compute(((UInt256)1).ToBigEndian()), peers.SnapValue));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(new[] { 1, 1 }));
                Assert.That(peers.Ordered[1].ResponsesDisposed, Is.EqualTo(1));
            }
        }
        finally
        {
            failFirst.TrySetResult();
            await ((Task)download).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Hosted_snapshot_cancellation_drains_the_only_supplier_and_releases_capacity(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int[] requests = new int[2];
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Interlocked.Increment(ref requests[supplier]);
                using CancellationTokenRegistration registration = call.ArgAt<CancellationToken>(1).Register(() => canceled.TrySetResult());
                started.TrySetResult();
                await release.Task;
                return peers.StorageSnapshotResponse(supplier);
            });
        }
        Task<HostedStorageSnapshot> download = peers.DownloadStorage(caller.Token);
        try
        {
            await started.Task.WaitAsync(token);
            await caller.CancelAsync();
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(new[] { 1, 0 }));
                Assert.That(download.IsCompleted, Is.False, "Cancellation must drain the late owned response before releasing its request slot.");
            }
            release.TrySetResult();
            Assert.That(async () => await download, Throws.InstanceOf<OperationCanceledException>());
            SemaphoreSlim capacity = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_snapRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(capacity.CurrentCount, Is.EqualTo(8));
                Assert.That(peers.Ordered.Select(peer => peer.ResponsesDisposed), Is.EqualTo(new[] { 1, 0 }));
                Assert.That(peers.Pool.AllPeers.Select(peer => peer.SleepingContexts), Is.All.EqualTo(AllocationContexts.None));
            }
            HostedStorageSnapshot storage = await peers.DownloadStorage(token);
            AssertStorageSnapshot(storage, peers.SnapAccount.StorageRoot,
                new KeyValuePair<ValueHash256, UInt256>(ValueKeccak.Compute(((UInt256)1).ToBigEndian()), peers.SnapValue));
        }
        finally
        {
            release.TrySetResult();
            await ((Task)download).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_hosted_download_root_failure_disconnects_the_sole_supplier_and_retries_an_honest_peer(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        int[] requests = new int[2];
        ValueHash256 path = ValueKeccak.Compute(((UInt256)1).ToBigEndian());
        SlotsAndProofs Response(bool honest) => new()
        {
            PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
            { new ArrayPoolList<PathWithStorageSlot>(honest ? [new(path, Rlp.Encode(peers.SnapValue))] : []) },
            Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>([peers.StorageLeaf])),
        };
        using (SlotsAndProofs incomplete = Response(false))
        {
            Assert.That(() => HostedStorageDownload.VerifyPage(
                new(ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes), peers.SnapAccount.ToStruct()), ValueKeccak.Zero,
                incomplete, Nethermind.Logging.NullLogManager.Instance), Throws.InstanceOf<InvalidDataException>());
        }
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int supplier = i;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Interlocked.Increment(ref requests[supplier]);
                return Task.FromResult(Response(supplier == 1));
            });
        }
        PeerInfo forged = peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!;
        PeerInfo honest = peers.Pool.GetPeer(peers.Ordered[1].SyncPeer.Node)!;
        MethodInfo download = typeof(ExecutionPeerTransport).GetMethod("DownloadStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<HostedStorageSnapshot> Download() =>
            (Task<HostedStorageSnapshot>)download.Invoke(peers.Transport,
                [peers.SnapHead, ExecutionPeers.SnapAddress, peers.SnapAccount, token])!;
        HostedStorageSnapshot storage = await Download();
        AssertStorageSnapshot(storage, peers.SnapAccount.StorageRoot, new KeyValuePair<ValueHash256, UInt256>(path, peers.SnapValue));
        MethodInfo isCooling = typeof(ExecutionPeerTransport).GetMethod("IsCooling", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(isCooling.Invoke(peers.Transport, [forged, AllocationContexts.Snap]), Is.True);
            Assert.That(isCooling.Invoke(peers.Transport, [honest, AllocationContexts.Snap]), Is.False);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requests[0], Is.EqualTo(1));
            Assert.That(requests[1], Is.GreaterThanOrEqualTo(1));
        }
        peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        peers.Ordered[1].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_hosted_download_does_not_retain_disconnected_suppliers(
        [Values] bool leavesBeforeSecondPage, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        HostedPages pages = new(peers);
        ValueHash256[] paths = pages.Paths;
        Account account = pages.Account;
        for (int i = 0; i < paths.Length; i++)
        {
            using SlotsAndProofs response = pages.Response(i);
            HostedStorageDownload.Page page = HostedStorageDownload.VerifyPage(
                new(ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes), account.ToStruct()),
                i == 0 ? ValueKeccak.Zero : paths[i - 1].IncrementPath(), response, Nethermind.Logging.NullLogManager.Instance);
            Assert.That(page.More, Is.EqualTo(i != paths.Length - 1), $"Page {i} must advance to the next real proof.");
        }
        TaskCompletionSource thirdPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WeakReference<PeerInfo> retired = TrackRetiredPeer(peers);
        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? first);
        first!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (call.ArgAt<StorageRange>(0).StartingHash == ValueKeccak.Zero)
            {
                peers.Clock.Advance(TimeSpan.FromMilliseconds(1));
                return Task.FromResult(pages.Response(0));
            }
            if (leavesBeforeSecondPage) peers.Pool.RemovePeer(peers.Ordered[0].SyncPeer);
            return Task.FromException<SlotsAndProofs>(new ExecutionDataUnavailableException("This supplier no longer has the remaining range."));
        });
        peers.Ordered[1].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? next);
        next!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            ValueHash256 start = call.ArgAt<StorageRange>(0).StartingHash!.Value;
            int index = start <= paths[1] ? 1 : 2;
            // Retire the first supplier after this page is accepted and before the third takes its peer snapshot.
            if (index == 1 && !leavesBeforeSecondPage)
                peers.Clock.BeforeNextTimer = () => peers.Pool.RemovePeer(peers.Ordered[0].SyncPeer);
            if (index == 2)
            {
                thirdPage.TrySetResult();
                await finish.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
            }
            return pages.Response(index);
        });
        MethodInfo method = typeof(ExecutionPeerTransport).GetMethod("DownloadStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<HostedStorageSnapshot> download =
            (Task<HostedStorageSnapshot>)method.Invoke(peers.Transport,
                [peers.SnapHead, ExecutionPeers.SnapAddress, account, token])!;
        try
        {
            await thirdPage.Task.WaitAsync(token);
            Assert.That(peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node), Is.Null);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            Assert.That(retired.TryGetTarget(out _), Is.False,
                "A download must release suppliers that can no longer receive final-root failure attribution.");
            finish.TrySetResult();
            HostedStorageSnapshot storage = await download;
            AssertStorageSnapshot(storage, account.StorageRoot,
                paths.Select((path, index) => new KeyValuePair<ValueHash256, UInt256>(path, (UInt256)(uint)(index + 1))).ToArray());
        }
        finally
        {
            finish.TrySetResult();
            await ((Task)download).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference<PeerInfo> TrackRetiredPeer(ExecutionPeers peers) => new(peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_invalid_mixed_download_page_does_not_cool_an_honest_contributor(
        [Values] bool faultySupplierDeparts, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        HostedPages pages = new(peers, commonPrefix: true);
        using (SlotsAndProofs response = pages.Response(0))
        {
            HostedStorageDownload.Page page = HostedStorageDownload.VerifyPage(
                new(ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes), pages.Account.ToStruct()),
                ValueKeccak.Zero, response, Nethermind.Logging.NullLogManager.Instance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.Slots, Has.Length.EqualTo(1));
                Assert.That(page.More, Is.True);
            }
        }
        using (SlotsAndProofs response = pages.Response(2, omit: true, start: pages.Paths[0].IncrementPath()))
        {
            Assert.That(() => HostedStorageDownload.VerifyPage(
                new(ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes), pages.Account.ToStruct()),
                pages.Paths[0].IncrementPath(), response, Nethermind.Logging.NullLogManager.Instance),
                Throws.TypeOf<InvalidDataException>());
        }
        bool retry = false;
        int[] calls = new int[2];
        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? honest);
        honest!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            calls[0]++;
            ValueHash256 start = call.ArgAt<StorageRange>(0).StartingHash!.Value;
            if (!retry && start != ValueKeccak.Zero)
            {
                retry = true;
                return Task.FromException<SlotsAndProofs>(new ExecutionDataUnavailableException("This page is temporarily unavailable."));
            }
            int page = start == ValueKeccak.Zero ? 0 : Array.FindIndex(pages.Paths, path => path.IncrementPath() == start) + 1;
            return Task.FromResult(pages.Response(page));
        });
        peers.Ordered[1].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? incomplete);
        incomplete!.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            calls[1]++;
            if (faultySupplierDeparts) peers.Pool.RemovePeer(peers.Ordered[1].SyncPeer);
            return Task.FromResult(pages.Response(2, omit: true, start: pages.Paths[0].IncrementPath()));
        });
        PeerInfo honestSupplier = peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!;
        PeerInfo faultySupplier = peers.Pool.GetPeer(peers.Ordered[1].SyncPeer.Node)!;
        MethodInfo method = typeof(ExecutionPeerTransport).GetMethod("DownloadStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<HostedStorageSnapshot> Download() =>
            (Task<HostedStorageSnapshot>)method.Invoke(peers.Transport,
                [peers.SnapHead, ExecutionPeers.SnapAddress, pages.Account, token])!;
        Assert.That(async () => await Download(), Throws.TypeOf<ExecutionDataUnavailableException>());

        HostedStorageSnapshot storage = await Download();
        AssertStorageSnapshot(storage, pages.Account.StorageRoot,
            pages.Paths.Select((path, index) => new KeyValuePair<ValueHash256, UInt256>(path, (UInt256)(uint)(index + 1))).ToArray());

        MethodInfo isCooling = typeof(ExecutionPeerTransport).GetMethod("IsCooling", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0], Is.EqualTo(5));
            Assert.That(calls[1], Is.EqualTo(1));
            Assert.That(isCooling.Invoke(peers.Transport, [honestSupplier, AllocationContexts.Snap]), Is.False);
            Assert.That(isCooling.Invoke(peers.Transport, [faultySupplier, AllocationContexts.Snap]), Is.EqualTo(!faultySupplierDeparts));
        }
        peers.Ordered[0].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        if (faultySupplierDeparts)
            peers.Ordered[1].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        else
            peers.Ordered[1].SyncPeer.Received(1).Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task State_cache_keys_include_the_account_address_and_storage_slot([Values] bool storage, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        if (storage)
        {
            UInt256 first = await peers.Transport.GetStorageAsync(peers.SnapHead, ExecutionPeers.SnapAddress, peers.SnapAccount, 1, token);
            UInt256 second = await peers.Transport.GetStorageAsync(peers.SnapHead, ExecutionPeers.SnapAddress, peers.SnapAccount, 2, token);
            UInt256 retained = await peers.Transport.GetStorageAsync(peers.SnapHead, ExecutionPeers.SnapAddress, peers.SnapAccount, 1, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo((UInt256)42));
                Assert.That(second, Is.EqualTo(UInt256.Zero));
                Assert.That(retained, Is.EqualTo((UInt256)42));
            }
        }
        else
        {
            Account first = await peers.Transport.GetAccountAsync(peers.SnapHead, ExecutionPeers.SnapAddress, token);
            Account second = await peers.Transport.GetAccountAsync(peers.SnapHead, Address.Zero, token);
            Account retained = await peers.Transport.GetAccountAsync(peers.SnapHead, ExecutionPeers.SnapAddress, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(peers.SnapAccount));
                Assert.That(second, Is.EqualTo(Account.TotallyEmpty));
                Assert.That(retained, Is.EqualTo(peers.SnapAccount));
            }
        }
        Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 2 }));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Storage_witness_requests_overlap_with_bounded_concurrency([Values] bool cancel, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        Channel<(ValueHash256 Path, TaskCompletionSource Reply)> started = Channel.CreateUnbounded<(ValueHash256, TaskCompletionSource)>();
        peers.Ordered[0].BeforeStorageResponse = (range, requestToken) =>
        {
            TaskCompletionSource reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Writer.TryWrite((range.StartingHash!.Value, reply));
            return reply.Task.WaitAsync(requestToken);
        };
        UInt256[] keys = [2, 1, 3, 1, 4];
        ValueHash256[] paths = keys.Select(static key => ValueKeccak.Compute(key.ToBigEndian())).ToArray();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<ExecutionAccountProof> pending = peers.Transport.GetProofAsync(peers.SnapHead, ExecutionPeers.SnapAddress, keys, stop.Token);
        try
        {
            (ValueHash256 Path, TaskCompletionSource Reply)[] first = new (ValueHash256, TaskCompletionSource)[3];
            for (int i = 0; i < first.Length; i++) first[i] = await started.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Select(static request => request.Path), Is.EquivalentTo(paths[..3]));
                Assert.That(started.Reader.TryPeek(out _), Is.False);
            }

            if (cancel)
            {
                await stop.CancelAsync();
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(started.Reader.TryPeek(out _), Is.False);
                    Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
                }
                return;
            }

            first.Single(request => request.Path == paths[2]).Reply.SetResult();
            (ValueHash256 nextPath, TaskCompletionSource nextReply) = await started.Reader.ReadAsync(token);
            Assert.That(nextPath, Is.EqualTo(paths[3]));
            nextReply.SetResult();
            foreach ((_, TaskCompletionSource reply) in first) reply.TrySetResult();
            (ValueHash256 lastPath, TaskCompletionSource lastReply) = await started.Reader.ReadAsync(token);
            Assert.That(lastPath, Is.EqualTo(paths[4]));
            lastReply.SetResult();

            ExecutionAccountProof proof = await pending;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(proof.StorageProofs.Select(static witness => witness.Key), Is.EqualTo(keys));
                Assert.That(proof.StorageProofs.Select(witness => ExecutionProofVerifier.VerifyStorage(peers.SnapAccount.StorageRoot, witness.Key, witness.Proof)),
                    Is.EqualTo(new UInt256[] { 0, 42, 0, 42, 0 }));
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(keys.Length + 1));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_receipts_do_not_share_mutable_rpc_metadata([Values] bool headerFirst, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        Block block = new(peers.Header, peers.Body);
        TxReceipt[] first = await peers.Transport.GetReceiptsAsync(block.Header, token, headerFirst ? null : block.Transactions.Length);
        first[0].BlockNumber = 123;
        first[0].BlockHash = Keccak.Compute("another block");
        first[0].TxHash = Keccak.Compute("another transaction");
        first[0].Index = 9;
        first[0].GasUsed = 77;

        TxReceipt[] second = await peers.Transport.GetReceiptsAsync(block.Header, token, headerFirst ? block.Transactions.Length : null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(second[0], Is.Not.SameAs(first[0]));
            Assert.That(second[0].BlockNumber, Is.EqualTo(peers.Receipts[0].BlockNumber));
            Assert.That(second[0].BlockHash, Is.EqualTo(peers.Receipts[0].BlockHash));
            Assert.That(second[0].TxHash, Is.EqualTo(peers.Receipts[0].TxHash));
            Assert.That(second[0].Index, Is.EqualTo(peers.Receipts[0].Index));
            Assert.That(second[0].GasUsed, Is.EqualTo(peers.Receipts[0].GasUsed));
            Assert.That(peers.Counts(AllocationContexts.Receipts), Is.EqualTo(new[] { 1 }));
        }

        Assert.That(async () => await peers.Transport.GetReceiptsAsync(block.Header, token, block.Transactions.Length + 1),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("receipt count"));
        Assert.That(peers.Counts(AllocationContexts.Receipts), Is.EqualTo(new[] { 1 }), "a cached root proof does not replace a later exact-count check");
    }

    [TestCaseSource(nameof(ReceiptCountBounds))]
    public void Receipt_count_limit_uses_the_authenticated_header_and_owning_fork(IReleaseSpec spec, ulong gasLimit, int? expected)
    {
        BlockHeader header = EmptyHeader();
        header.GasLimit = gasLimit;
        Assert.That(ExecutionPeerTransport.GetReceiptCountLimit(header, spec), Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> ReceiptCountBounds()
    {
        yield return new TestCaseData(Frontier.Instance, 42_000UL, 4);
        yield return new TestCaseData(London.Instance, 42_000UL, 2);
        yield return new TestCaseData(Amsterdam.Instance, 48_000UL, 4);
        yield return new TestCaseData(Eip8141Prototype.Instance, 48_000UL, 5);
        yield return new TestCaseData(new ReleaseSpec { IsEip2780Enabled = true, IsEip3529Enabled = true }, 48_000UL, 5);
        yield return new TestCaseData(new ReleaseSpec { IsEip8141Enabled = true, IsEip3529Enabled = true }, 48_000UL, 6);
        yield return new TestCaseData(new ReleaseSpec { IsEip3298Enabled = true }, 42_000UL, null);
        yield return new TestCaseData(new ReleaseSpec { IsEip3298Enabled = true, IsEip7778Enabled = true }, 42_000UL, 2);
        yield return new TestCaseData(Frontier.Instance, 10_499UL, 0);
        yield return new TestCaseData(Frontier.Instance, 10_500UL, 1);
        yield return new TestCaseData(Frontier.Instance, ulong.MaxValue, BlockBodyDecoder.TransactionsCountLimit.Limit);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Header_only_receipts_bound_decoding_without_requiring_an_exact_transaction_count(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        TxReceipt[] receipts = await peers.Transport.GetReceiptsAsync(peers.Header, token);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(receipts, Has.Length.EqualTo(peers.Receipts.Length));
        Assert.That(peers.Ordered[0].LastReceiptCounts.ToArray(), Is.EqualTo(new[]
        {
            ExecutionPeerTransport.GetReceiptCountLimit(peers.Header, peers.Transport.SpecProvider.GetSpec(peers.Header))!.Value,
        }));
        Assert.That(peers.Counts(AllocationContexts.Bodies), Is.EqualTo(new[] { 0 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_incomplete_receipt_tail_is_retried_before_root_authenticated_results_are_returned(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        peers.Ordered[0].MissingReceipts = true;

        TxReceipt[] receipts = await peers.Transport.GetReceiptsAsync(peers.Header, token);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(receipts, Has.Length.EqualTo(peers.Receipts.Length));
        Assert.That(peers.Counts(AllocationContexts.Receipts), Is.EqualTo(new[] { 1, 1 }));
        Assert.That(peers.Counts(AllocationContexts.Bodies), Is.EqualTo(new[] { 0, 0 }));
        Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_requests_use_authenticated_context_for_eth70_paging(
        [Values] bool paged, [Values] bool exactCount, CancellationToken token)
    {
        await using ReceiptPeers peers = new(paged);
        BlockHeader header = peers.AddBlock(100);

        TxReceipt[] receipts = await peers.Transport.GetReceiptsAsync(header, token, exactCount ? 2 : null);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(receipts.Select(receipt => receipt.GasUsedTotal), Is.EqualTo(new ulong[] { 21_000, 42_000 }));
        Assert.That(receipts.Select(receipt => receipt.Logs![0].Data[0]), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(peers.Primary.Requests.Select(request => request.Offset), Is.EqualTo(paged ? new long[] { 0, 1 } : new long[] { 0 }));
        Assert.That(peers.Fallback.Requests, Is.Empty, "a complete fallback makes missing paging context fail without a timeout");
        Assert.That(peers.Server.FindHeader(header.Hash!), Is.Null);
        Assert.That(peers.Sessions.Sum(peer => peer.BodyRequests), Is.Zero);
        Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Paged_receipts_reject_invalid_data_and_retry_without_retaining_context(
        [Values("root", "count", "size")] string invalid, CancellationToken token)
    {
        await using ReceiptPeers peers = new(true);
        BlockHeader header = peers.AddBlock(100);
        TxReceipt[] valid = peers.Blocks[header.Hash!].Receipts;
        peers.Primary.Respond = request =>
        {
            if (invalid == "root")
            {
                TxReceipt[] forged = [new(valid[0]) { Logs = [new LogEntry(Address.Zero, [0xff], [])] }, valid[1]];
                peers.Reply(request, forged);
            }
            else
            {
                TxReceipt[] oversized = invalid == "count"
                    ? Enumerable.Repeat(valid[0], ExecutionPeerTransport.GetReceiptCountLimit(header, peers.Transport.SpecProvider.GetSpec(header))!.Value + 1).ToArray()
                    : [new(valid[0]) { Logs = [new LogEntry(Address.Zero, new byte[checked((int)(header.GasLimit / 8 + 1))], [])] }];
                try { request.Peer.Reply(request, oversized, invalid == "size"); }
                catch (SubprotocolException exception)
                {
                    request.Peer.WireErrors.Enqueue(exception);
                }
            }
        };

        TxReceipt[] receipts = await peers.Transport.GetReceiptsAsync(header, token);
        TxReceipt[] cached = await peers.Transport.GetReceiptsAsync(header, token, 2);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(receipts.Select(receipt => receipt.Logs![0].Data[0]), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(cached.Select(receipt => receipt.Logs![0].Data[0]), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(peers.Fallback.Requests, Has.Count.EqualTo(1));
        Assert.That(peers.Primary.Requests, Has.Count.EqualTo(invalid == "root" ? 2 : 1));
        Assert.That(peers.Primary.WireErrors.Select(error => error.Message),
            invalid == "count" ? Has.Some.Contains("exceeds the request") : Is.Empty);
        Assert.That(peers.Server.FindHeader(header.Hash!), Is.Null);
        Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Canceling_a_receipt_waiter_preserves_the_shared_paging_owner(CancellationToken token)
    {
        await using ReceiptPeers peers = new(true);
        peers.Primary.Respond = null;
        peers.Fallback.SyncPeer.IsInitialized = false;
        BlockHeader header = peers.AddBlock(100);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<TxReceipt[]> canceled = peers.Transport.GetReceiptsAsync(header, caller.Token);
        ReceiptRequest first = await peers.Requests.Reader.ReadAsync(token);
        Task<TxReceipt[]> survivor = peers.Transport.GetReceiptsAsync(header, token, 2);
        try
        {
            await caller.CancelAsync();
            Assert.That(async () => await canceled, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(peers.Server.FindHeader(header.Hash!), Is.Not.Null);
            peers.Reply(first);
            ReceiptRequest continuation = await peers.Requests.Reader.ReadAsync(token);
            peers.Reply(continuation);
            Assert.That(await survivor.WaitAsync(token), Has.Length.EqualTo(2));
            using IDisposable assertionScope = Assert.EnterMultipleScope();
            Assert.That(peers.Primary.Requests, Has.Count.EqualTo(2));
            Assert.That(peers.Fallback.Requests, Is.Empty);
            Assert.That(peers.Server.FindHeader(header.Hash!), Is.Null);
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)Task.WhenAll(canceled, survivor)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_contexts_are_bounded_by_admitted_bulk_requests(CancellationToken token)
    {
        await using ReceiptPeers peers = new(false);
        foreach (ReceiptPeer peer in peers.Sessions) peer.Respond = null;
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number => peers.AddBlock((ulong)number)).ToArray();
        Task<TxReceipt[]>[] requests = headers.Select(header => peers.Transport.GetReceiptsAsync(header, token)).ToArray();
        try
        {
            ReceiptRequest[] active = new ReceiptRequest[3];
            for (int i = 0; i < active.Length; i++) active[i] = await peers.Requests.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(active.Select(request => request.Hash).Distinct().Count(), Is.EqualTo(3));
                Assert.That(headers.Count(header => peers.Server.FindHeader(header.Hash!) is not null), Is.EqualTo(3));
                Assert.That(peers.Requests.Reader.TryRead(out _), Is.False);
            }
            Assert.That((await peers.Transport.GetHeaderByHashAsync(headers[3].Hash!, token)).Hash, Is.EqualTo(headers[3].Hash));
            Hash256 completed = active[0].Hash;
            peers.Reply(active[0]);
            await requests[Array.FindIndex(headers, header => header.Hash == completed)].WaitAsync(token);
            ReceiptRequest fourth = await peers.Requests.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(fourth.Hash, Is.EqualTo(headers[3].Hash));
                Assert.That(peers.Server.FindHeader(completed), Is.Null);
                Assert.That(headers.Count(header => peers.Server.FindHeader(header.Hash!) is not null), Is.EqualTo(3));
                Assert.That(peers.Requests.Reader.TryRead(out _), Is.False);
            }
            foreach (ReceiptRequest request in active.Skip(1).Append(fourth)) peers.Reply(request);
            await Task.WhenAll(requests).WaitAsync(token);
            using IDisposable assertionScope = Assert.EnterMultipleScope();
            Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
            Assert.That(peers.Sessions.Sum(peer => peer.BodyRequests), Is.Zero);
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)Task.WhenAll(requests)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Stopping_paged_receipts_joins_cleanup_before_disposing_services(CancellationToken token)
    {
        await using ReceiptPeers peers = new(true);
        peers.Primary.Respond = null;
        peers.Fallback.SyncPeer.IsInitialized = false;
        BlockHeader header = peers.AddBlock(100);
        Task<TxReceipt[]> request = peers.Transport.GetReceiptsAsync(header, token);
        try
        {
            peers.Reply(await peers.Requests.Reader.ReadAsync(token));
            ReceiptRequest continuation = await peers.Requests.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(continuation.Offset, Is.EqualTo(1));
                Assert.That(peers.Server.FindHeader(header.Hash!), Is.Not.Null);
            }
            await peers.DisposeAsync();
            Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
            using IDisposable assertionScope = Assert.EnterMultipleScope();
            Assert.That(peers.Server.FindHeader(header.Hash!), Is.Null);
            Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_context_detaches_header_fields_and_preserves_server_contract(CancellationToken token)
    {
        await using ReceiptPeers peers = new(false);
        peers.Primary.Respond = null;
        BlockHeader header = peers.AddBlock(100);
        Task<TxReceipt[]> request = peers.Transport.GetReceiptsAsync(header, token);
        ReceiptRequest wire = await peers.Requests.Reader.ReadAsync(token);
        BlockHeader owned = peers.Server.FindHeader(header.Hash!)!;
        Assert.That(owned, Is.Not.Null);
        try
        {
            ulong gasLimit = owned.GasLimit;
            ulong timestamp = owned.Timestamp;
            header.GasLimit = 0;
            header.GasUsed = 0;
            header.Timestamp = ulong.MaxValue;
            using IOwnedReadOnlyList<byte> unavailable = peers.Server.FindHeadersRlp(header.Hash!, 1, 0, false);
            using MemoryManager<byte>? genesisRlp = peers.Server.FindBlockRlp(peers.Server.Genesis.Hash!);
            using MemoryManager<byte>? unavailableBlock = peers.Server.FindBlockRlp(header.Hash!);
            using ArrayPoolList<byte> receiptsDestination = new(1) { 0x7f };
            bool appended = peers.Server.TryAppendReceipts(header.Hash!, new ReceiptMessageDecoder(), withBloom: true, receiptsDestination);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(owned, Is.Not.SameAs(header));
                Assert.That(owned.GasLimit, Is.EqualTo(gasLimit));
                Assert.That(owned.Timestamp, Is.EqualTo(timestamp));
                Assert.That(peers.Server.FindHeader(peers.Server.Genesis.Hash!), Is.SameAs(peers.Server.Genesis));
                Assert.That(genesisRlp, Is.Null);
                Assert.That(peers.Server.FindHash(0), Is.EqualTo(peers.Server.Genesis.Hash));
                Assert.That(unavailableBlock, Is.Null);
                Assert.That(unavailable, Is.Empty);
                Assert.That(peers.Server.FindHash(header.Number), Is.Null);
                Assert.That(peers.Server.GetReceipts(header.Hash!), Is.Null);
                Assert.That(appended, Is.False);
                Assert.That(receiptsDestination.ToArray(), Is.EqualTo(new byte[] { 0x7f }));
            }
            peers.Reply(wire);
            TxReceipt[] completed = await request.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Has.Length.EqualTo(2));
                Assert.That(peers.Server.FindHeader(header.Hash!), Is.Null);
            }
            BlockHeader replacement = owned.Clone();
            ExecutionPeerTransport.LightSyncServer server = (ExecutionPeerTransport.LightSyncServer)peers.Server;
            server.AddReceiptHeader(replacement);
            try
            {
                server.RemoveReceiptHeader(owned);
                Assert.That(server.FindHeader(header.Hash!), Is.SameAs(replacement), "an old owner cannot remove a later registration");
            }
            finally { server.RemoveReceiptHeader(replacement); }
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)request).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_prefetch_reserves_a_request_slot_for_authenticated_headers([Values] bool mixed, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (context, cancellation) => context == AllocationContexts.Headers
            ? Task.CompletedTask : release.Task.WaitAsync(cancellation);
        Task[] active = await StartBulkRequestsAsync(peers, mixed, token);
        Task queued = peers.RequestPayload(AllocationContexts.Bodies, 4, token);
        try
        {
            Task header = peers.Request(AllocationContexts.Headers, token);
            Assert.That(header.IsCompleted, Is.True, "a responsive header peer must not queue behind the four slow payloads");
            await header;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.BulkRequests, Is.EqualTo(3));
                Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1 }));
                Assert.That(queued.IsCompleted, Is.False);
                Assert.That(active.All(task => !task.IsCompleted), Is.True);
            }
            release.SetResult();
            await Task.WhenAll(active.Append(queued));
            Assert.That(peers.BulkRequests, Is.EqualTo(4));
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Queued_payload_caller_cancellation_preserves_header_capacity_and_releases_budget(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (context, cancellation) => context == AllocationContexts.Headers
            ? Task.CompletedTask : release.Task.WaitAsync(cancellation);
        Task[] active = await StartBulkRequestsAsync(peers, mixed: true, token);
        Task queued = peers.RequestPayload(AllocationContexts.Bodies, 4, caller.Token);
        try
        {
            caller.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            await peers.Request(AllocationContexts.Headers, token);
            Assert.That(peers.BulkRequests, Is.EqualTo(3));

            release.SetResult();
            await Task.WhenAll(active);
            await peers.RequestPayload(AllocationContexts.Bodies, 4, token);
            await peers.RequestPayload(AllocationContexts.Bodies, 5, token);
            Assert.That(peers.BulkRequests, Is.EqualTo(5));
        }
        finally { release.TrySetResult(); }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Queued_payload_deadline_does_not_leak_bulk_request_budget(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (context, _) => context == AllocationContexts.Headers
            ? Task.CompletedTask : release.Task;
        Task[] active = [];
        Task? queued = null;
        try
        {
            active = await StartBulkRequestsAsync(peers, mixed: false, token);
            queued = peers.RequestPayload(AllocationContexts.Bodies, 4, token);
            peers.Clock.Advance(TimeSpan.FromSeconds(30));
            RpcException error = (await Assert.ThrowsAsync<RpcException>(async () => await queued))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.Code, Is.EqualTo(-32000));
                Assert.That(peers.BulkRequests, Is.EqualTo(3));
                Assert.That(active.All(task => !task.IsCompleted), Is.True);
            }
            await peers.Request(AllocationContexts.Headers, token);

            release.SetResult();
            await Task.WhenAll(active).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await peers.RequestPayload(AllocationContexts.Bodies, 4, token);
            Assert.That(peers.BulkRequests, Is.EqualTo(4));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(queued is null ? active : active.Append(queued)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bulk_reservation_shutdown_cancels_queued_payloads_and_joins_active_owners(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, cancellation) =>
        {
            using CancellationTokenRegistration registration = cancellation.Register(() => canceled.TrySetResult());
            await release.Task;
        };
        Task[] active = [];
        Task? queued = null;
        Task? shutdown = null;
        try
        {
            active = await StartBulkRequestsAsync(peers, mixed: false, token);
            queued = peers.RequestPayload(AllocationContexts.Bodies, 4, token);
            shutdown = peers.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(token);
            Assert.That(shutdown.IsCompleted, Is.False, "the three bulk owners must release their reservations before disposal completes");
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            foreach (Task request in active)
                await Assert.CatchAsync<OperationCanceledException>(async () => await request);

            release.SetResult();
            await shutdown;
            Assert.That(peers.BulkRequests, Is.EqualTo(3));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(queued is null ? active : active.Append(queued)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (shutdown is not null) await shutdown;
        }
    }

    private static async Task<Task[]> StartBulkRequestsAsync(ExecutionPeers peers, bool mixed, CancellationToken token)
    {
        Task[] requests = new Task[3];
        for (int i = 0; i < requests.Length; i++)
        {
            AllocationContexts context = mixed ? i switch
            {
                0 => AllocationContexts.Bodies,
                1 => AllocationContexts.Receipts,
                _ => AllocationContexts.BlockAccessLists,
            } : AllocationContexts.Bodies;
            requests[i] = context == AllocationContexts.BlockAccessLists
                ? peers.Request(context, token) : peers.RequestPayload(context, i + 1, token);
            await peers.Started.Reader.ReadAsync(token);
        }
        return requests;
    }

    [TestCase(29, 7, false, -1)]
    [TestCase(30, 8, false, -1)]
    [TestCase(30, 7, false, 7)]
    [TestCase(30, 7, true, 8)]
    [CancelAfter(30_000)]
    public async Task Snap_capacity_reserves_connections_only_below_its_available_threshold(
        int peerCount, int availableSnap, bool firstCandidateIsPriority, int victim, CancellationToken token)
    {
        await using ExecutionPeers peers = new(peerCount, snap1: true);
        if (firstCandidateIsPriority) peers.Ordered[availableSnap].SyncPeer.IsPriority = true;

        int connected = await RunSnapCapacityTickAsync(peers, availableSnap, token);

        Assert.That(connected, Is.EqualTo(availableSnap));
        AssertSnapCapacityVictim(peers, victim);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_capacity_uses_the_same_cooldown_expiry_as_requests(
        [Values] bool invalid, [Values] bool expired, CancellationToken token)
    {
        await using ExecutionPeers peers = new(30, snap1: true);
        peers.Ordered[0].InvalidData = invalid;
        if (!invalid) peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("Selected state unavailable."));
        await peers.Request(AllocationContexts.Snap, token);
        peers.Ordered[0].InvalidData = false;
        peers.Ordered[0].BeforeResponse = null;
        int expirySeconds = invalid ? 60 : 15;
        peers.Clock.Advance(TimeSpan.FromSeconds(expirySeconds - (expired ? 0 : 1) - 10));

        int connected = await RunSnapCapacityTickAsync(peers, 8, token);

        Assert.That(connected, Is.EqualTo(8), "cooldown changes availability, not connected SNAP capability");
        AssertSnapCapacityVictim(peers, expired ? -1 : 8);
    }

    private static async Task<int> RunSnapCapacityTickAsync(ExecutionPeers peers, int snapPeers, CancellationToken token)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool observing = false;
        ISnapSyncPeer snap = Substitute.For<ISnapSyncPeer>();
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            bool supported = i < snapPeers;
            peers.Ordered[i].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(call =>
            {
                call[1] = supported ? snap : null;
                if (Volatile.Read(ref observing)) entered.TrySetResult();
                return supported;
            });
        }
        Assert.That(peers.Transport.SnapPeerCount, Is.EqualTo(snapPeers));
        Task worker = (Task)typeof(ExecutionPeerTransport)
            .GetMethod("MaintainSnapCapacityAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(peers.Transport, null)!;
        typeof(ExecutionPeerTransport).GetField("_snapCapacityTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(peers.Transport, worker);
        try
        {
            Assert.That(peers.Clock.ActiveTimerCount, Is.EqualTo(1), "the capacity worker must use the injected clock");
            Volatile.Write(ref observing, true);
            peers.Clock.Advance(TimeSpan.FromSeconds(9));
            Assert.That(entered.Task.IsCompleted, Is.False, "capacity is checked on the ten-second timer tick");
            peers.Clock.Advance(TimeSpan.FromSeconds(1));
            await entered.Task.WaitAsync(token);
            return peers.Transport.SnapPeerCount;
        }
        finally { await peers.DisposeAsync(); }
    }

    private static void AssertSnapCapacityVictim(ExecutionPeers peers, int victim)
    {
        for (int i = 0; i < peers.Ordered.Length; i++)
            peers.Ordered[i].SyncPeer.Received(i == victim ? 1 : 0).Disconnect(DisconnectReason.DropWorstPeer,
                "Reserving light-client connection capacity for SNAP peers");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_state_routes_authenticate_before_preferring_the_peer(
        [Values(0, 1, 2, 3)] int operation, [Values] bool snap2, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: !snap2, snap2: snap2);
        peers.Ordered[0].InvalidData = true;

        await peers.RequestSnap(operation, token);
        await peers.RequestSnap(operation, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1, operation == 3 ? 4 : 1 }));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_cooldown_policy_expires_without_wall_time_or_changing_connected_count([Values] bool invalid, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        peers.Ordered[0].InvalidData = invalid;
        if (!invalid) peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("Selected state unavailable."));
        await peers.Request(AllocationContexts.Snap, token);
        peers.Pool.RemovePeer(peers.Ordered[1].SyncPeer);
        peers.Ordered[0].InvalidData = false;
        peers.Ordered[0].BeforeResponse = null;
        peers.Clock.Advance(TimeSpan.FromSeconds(invalid ? 59 : 14));
        Task recovered = peers.Request(AllocationContexts.Snap, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.IsCompleted, Is.False);
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(peers.Transport.SnapPeerCount, Is.EqualTo(1), "the status metric counts connected SNAP capability, including a cooling peer");
        }

        peers.Clock.Advance(TimeSpan.FromSeconds(1));
        await recovered;

        Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 2, 1 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Unknown_header_hash_does_not_cool_other_header_requests(CancellationToken token)
    {
        await using ExecutionPeers peers = new(3);
        Hash256 unknown = Keccak.Compute("unknown block");
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.SyncPeer.GetHeadBlockHeader(unknown, Arg.Any<CancellationToken>()).Returns((BlockHeader?)null);

        Task<BlockHeader> missing = peers.Transport.GetHeaderByHashAsync(unknown, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.That(async () => await missing, Throws.TypeOf<ExecutionDataUnavailableException>());
        Task<BlockHeader> known = peers.Transport.GetHeaderByHashAsync(peers.Header.Hash!, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(known.IsCompletedSuccessfully, Is.True);
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
        Assert.That((await known).Hash, Is.EqualTo(peers.Header.Hash));
        foreach (ExecutionPeer peer in peers.Ordered) peer.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Unavailable_state_does_not_cool_peers_for_current_state_reads([Values] bool storage, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        Hash256 unavailable = Keccak.Compute("old unavailable state");
        VerifiedHead old = peers.SnapHead with { StateRoot = unavailable };
        foreach (ExecutionPeer peer in peers.Ordered)
        {
            peer.SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
            snap!.GetAccountRange(Arg.Is<AccountRange>(range => range.RootHash == unavailable), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new AccountsAndProofs()));
            snap.GetStorageRange(Arg.Is<StorageRange>(range => range.RootHash == unavailable), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new SlotsAndProofs()));
        }
        Task absent = storage ? peers.Transport.GetStorageAsync(old, ExecutionPeers.SnapAddress, peers.SnapAccount, 1, token)
            : peers.Transport.GetAccountAsync(old, ExecutionPeers.SnapAddress, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.That(async () => await absent, Throws.TypeOf<ExecutionDataUnavailableException>());

        await peers.RequestSnap(storage ? 1 : 0, token);

        Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        foreach (ExecutionPeer peer in peers.Ordered) peer.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Canonical_sibling_ancestor_chains_do_not_fault_honest_suppliers([Values] bool honestFallback, CancellationToken token)
    {
        await using ExecutionPeers peers = new(honestFallback ? 2 : 3);
        foreach (ExecutionPeer peer in peers.Ordered) peer.DivergentAncestors = true;
        if (honestFallback) peers.Ordered[^1].DivergentAncestors = false;

        Task<Hash256[]> request = peers.Transport.GetAncestorHashesAsync(peers.Head, 0, token);
        if (honestFallback)
        {
            Assert.That(await request, Is.EqualTo(peers.Chain.Select(header => header.Hash)));
        }
        else Assert.That(async () => await request, Throws.TypeOf<ExecutionDataUnavailableException>());
        Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task An_ancestor_supplier_changing_branches_between_pages_is_unavailable(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, chainLength: 257);
        BlockHeader[] sibling = HistoryChain(256, 1);
        ExecutionPeer changing = peers.Ordered[0];
        int pages = 0;
        changing.SyncPeer.Configure().GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int first = checked((int)call.ArgAt<ulong>(0));
                int count = call.ArgAt<int>(1);
                pages++;
                BlockHeader[] chain = first == 0 ? peers.Chain : sibling;
                return Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(new TrackedResponse<BlockHeader>(
                    chain.AsSpan(first, count).ToArray(), () => Interlocked.Increment(ref changing.ResponsesDisposed)));
            });

        Hash256[] hashes = await peers.Transport.GetAncestorHashesAsync(peers.Head, 0, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes, Is.EqualTo(peers.Chain.Select(header => header.Hash)));
            Assert.That(pages, Is.EqualTo(2));
            Assert.That(changing.ResponsesDisposed, Is.EqualTo(2));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
        changing.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Ancestor_pages_distinguish_empty_data_from_excess_headers([Values] bool excess, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        peers.Ordered[0].AncestorCountOffset = excess ? 1 : 0;
        peers.Ordered[0].MissingAncestors = !excess;

        Hash256[] hashes = await peers.Transport.GetAncestorHashesAsync(peers.Head, 0, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes, Is.EqualTo(peers.Chain.Select(header => header.Hash)));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
            Assert.That(HistoryCooldowns(peers).Count, Is.EqualTo(excess ? 1 : 0));
        }
        if (excess)
            peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
        else
            peers.Ordered[0].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [TestCase(1, 3)]
    [TestCase(2, 257)]
    [TestCase(128, 257)]
    [CancelAfter(30_000)]
    public async Task Ancestor_queries_consume_short_nonempty_pages(int pageSize, int chainLength, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, chainLength: chainLength);
        peers.Ordered[0].AncestorPageSize = pageSize;

        Hash256[] hashes = await peers.Transport.GetAncestorHashesAsync(peers.Head, 0, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes, Is.EqualTo(peers.Chain.Select(header => header.Hash)));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { (chainLength + pageSize - 1) / pageSize }));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(peers.Counts(AllocationContexts.Headers)[0]));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Fee_history_reuses_verified_headers_from_anchored_page([Values] bool sibling, CancellationToken token)
    {
        await using ExecutionPeers peers = new(sibling ? 2 : 1, chainLength: 10);
        ExecutionPeer supplier = peers.Ordered[^1];
        if (sibling) peers.Ordered[0].DivergentAncestors = true;
        using RpcBackend rpc = new(peers.Transport, () => peers.Head, 11155111, specProvider: peers.Transport.SpecProvider, blockForRpcFactory: RpcTestExtensions.TestBlockForRpcFactory);

        JsonElement result = await rpc.GetFeeHistoryAsync(10, JsonSerializer.SerializeToElement("finalized"), [], token);
        JsonElement overlapping = await rpc.GetFeeHistoryAsync(5, JsonSerializer.SerializeToElement("0x8"), [], token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("oldestBlock").GetString(), Is.EqualTo("0x0"));
            Assert.That(result.GetProperty("gasUsedRatio").GetArrayLength(), Is.EqualTo(10));
            Assert.That(result.TryGetProperty("reward", out _), Is.False);
            Assert.That(overlapping.GetProperty("oldestBlock").GetString(), Is.EqualTo("0x4"));
            Assert.That(overlapping.GetProperty("gasUsedRatio").GetArrayLength(), Is.EqualTo(5));
            Assert.That(supplier.ResponsesDisposed, Is.EqualTo(1));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
        await supplier.SyncPeer.Received(1).GetBlockHeaders(0UL, 9, 0, Arg.Any<CancellationToken>());
        foreach (ExecutionPeer peer in peers.Ordered)
        {
            Hash256? initialHash = peer.SyncPeer.HeadHash;
            await peer.SyncPeer.DidNotReceive().GetHeadBlockHeader(
                Arg.Is<Hash256?>(hash => hash != peers.Header.Hash && hash != initialHash), Arg.Any<CancellationToken>());
            peer.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Cached_ancestor_pages_follow_the_selected_branch_and_detach_returned_headers(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, chainLength: 4);
        VerifiedHead original = peers.Head;
        BlockHeader originalHead = await peers.Transport.GetHeaderAsync(original, token);
        Hash256 expectedParent = new(originalHead.ParentHash!.ValueHash256);
        BlockHeader[] first = await peers.Transport.GetRecentHeadersAsync(originalHead, 3, token);
        first[1].Hash!.Bytes[0] ^= 0xff;

        for (int i = 1; i < peers.Chain.Length; i++)
        {
            BlockHeader sibling = peers.Chain[i].Clone();
            sibling.ExtraData = [0x42];
            sibling.ParentHash = peers.Chain[i - 1].Hash;
            sibling.Hash = sibling.CalculateHash();
            peers.Chain[i] = sibling;
            peers.Headers[new(sibling.Hash.ValueHash256)] = sibling;
        }

        BlockHeader oldParent = await peers.Transport.GetCanonicalHeaderAsync(original, 2, token);
        BlockHeader siblingHead = await peers.Transport.GetHeaderAsync(peers.Head, token);
        BlockHeader[] fork = await peers.Transport.GetRecentHeadersAsync(siblingHead, 3, token);
        BlockHeader siblingParent = await peers.Transport.GetCanonicalHeaderAsync(peers.Head, 2, token);
        siblingParent.Hash!.Bytes[0] ^= 0xff;
        BlockHeader repeated = await peers.Transport.GetHeaderByHashAsync(siblingHead.ParentHash!, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldParent.Hash, Is.EqualTo(expectedParent));
            Assert.That(fork.Select(header => header.Hash), Is.EqualTo(peers.Chain.Skip(1).Select(header => header.Hash)));
            Assert.That(repeated.Hash, Is.EqualTo(siblingHead.ParentHash));
            Assert.That(repeated.Hash, Is.Not.EqualTo(expectedParent));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(2));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap2_unavailable_BAL_placeholder_preserves_the_supplier_and_retries_available_data(
        [Values] bool fallback, CancellationToken token)
    {
        await using ExecutionPeers peers = new(fallback ? 2 : 1, snap2: true, ethVersion: 69);
        ExecutionPeer unavailable = peers.Ordered[0];
        unavailable.SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
        snap!.Configure().GetBlockAccessLists(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                unavailable.Calls.AddOrUpdate(AllocationContexts.BlockAccessLists, 1, static (_, count) => count + 1);
                BlockAccessListsMessage response = new BlockAccessListsMessageSerializer().Deserialize([0xc3, 42, 0xc1, 0x80]);
                Assert.That(response.BlockAccessLists.Count, Is.EqualTo(1));
                bool empty = response.BlockAccessLists[0].IsEmpty;
                Assert.That(empty, Is.True);
                return Task.FromResult(response.BlockAccessLists);
            });

        Task<ReadOnlyBlockAccessList> request = peers.Transport.GetBlockAccessListAsync(peers.Header, token);
        if (fallback)
        {
            Assert.That((await request).WireHash, Is.EqualTo(peers.Header.BlockAccessListHash));
            await peers.Transport.GetBlockAccessListAsync(peers.Header, token);
        }
        else Assert.That(async () => await request, Throws.TypeOf<ExecutionDataUnavailableException>());
        await peers.RequestSnap(0, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(fallback ? new[] { 1, 1 } : new[] { 1 }));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
        unavailable.SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_rejects_a_well_formed_BAL_with_the_wrong_commitment_before_caching(
        [Values] bool snap2, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap2: snap2, ethVersion: snap2 ? (byte)69 : (byte)71);
        ExecutionPeer invalid = peers.Ordered[0];
        ExecutionPeer valid = peers.Ordered[1];
        invalid.BalPayload = BlockAccessListDecoder.EncodeToBytes(new ReadOnlyBlockAccessList([new(Address.Zero, [], [], [], [], [])], 1));

        ReadOnlyBlockAccessList first = await peers.Transport.GetBlockAccessListAsync(peers.Header, token);
        ReadOnlyBlockAccessList cached = await peers.Transport.GetBlockAccessListAsync(peers.Header, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.WireHash, Is.EqualTo(peers.Header.BlockAccessListHash));
            Assert.That(cached, Is.SameAs(first));
            Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(invalid.ResponsesDisposed, Is.EqualTo(1));
            Assert.That(valid.ResponsesDisposed, Is.EqualTo(1));
        }
        invalid.SyncPeer.Received(1).Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Concurrent_BAL_requests_share_one_download_and_caller_cancellation(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.BeforeResponse = (_, stopping) => release.Task.WaitAsync(stopping);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<ReadOnlyBlockAccessList> canceled = peers.Transport.GetBlockAccessListAsync(peers.Header, caller.Token);
        Task<ReadOnlyBlockAccessList>[] remaining = Enumerable.Range(0, 3)
            .Select(_ => peers.Transport.GetBlockAccessListAsync(peers.Header, token)).ToArray();
        try
        {
            peers.Clock.Advance(BulkHedgeDelay);
            await peers.Started.Reader.ReadAsync(token);
            await peers.Started.Reader.ReadAsync(token);
            await caller.CancelAsync();
            Assert.That(async () => await canceled, Throws.InstanceOf<OperationCanceledException>());
            release.SetResult();
            ReadOnlyBlockAccessList[] lists = await Task.WhenAll(remaining);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lists, Has.All.Property(nameof(ReadOnlyBlockAccessList.WireHash)).EqualTo(peers.Header.BlockAccessListHash));
                Assert.That(peers.Counts(AllocationContexts.BlockAccessLists).Sum(), Is.EqualTo(2));
            }
        }
        finally
        {
            release.TrySetResult();
            await ((Task)Task.WhenAll(remaining)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_repeatedly_silent_preferred_peer_is_demoted_without_penalizing_one_healthy_hedge(
        [Values("proof", "ancestors", "history")] string route, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        AllocationContexts context = route == "proof" ? AllocationContexts.Snap : AllocationContexts.Headers;
        if (route == "proof") await peers.RequestSnap(0, token);
        else await peers.Request(context, token);
        Assert.That(PreferredHistoryPeers(peers)[context].SyncPeer, Is.SameAs(peers.Ordered[0].SyncPeer));
        peers.Ordered[0].BeforeResponse = static (_, stopping) => Task.Delay(Timeout.Infinite, stopping);
        for (int i = 0; i < 4; i++)
        {
            if (route == "proof") await peers.RequestSnap(3, token);
            else if (route == "ancestors") await peers.RequestDirect(context, token);
            else
            {
                Task<BlockHeader[]> request = (Task<BlockHeader[]>)typeof(ExecutionPeerTransport)
                    .GetMethod("FetchLogHeaderPageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(peers.Transport, [peers.Header, peers.Chain.Length - 1, token])!;
                Assert.That((await request).Select(header => header.Hash), Is.EqualTo(peers.Chain.SkipLast(1).Select(header => header.Hash)));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(context)[0], Is.EqualTo(5));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(PreferredHistoryPeers(peers)[context].SyncPeer, Is.SameAs(peers.Ordered[1].SyncPeer));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Successful_requests_reset_the_preferred_peers_hedge_loss_count(
        [Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        await peers.RequestDirect(context, token);
        PeerInfo original = PreferredHistoryPeers(peers)[context];
        for (int round = 0; round < 2; round++)
        {
            peers.Ordered[0].BeforeResponse = static (_, stopping) => Task.Delay(Timeout.Infinite, stopping);
            for (int loss = 0; loss < 2; loss++) await peers.RequestDirect(context, token);
            Assert.That(PreferredHistoryPeers(peers)[context], Is.SameAs(original));
            peers.Ordered[0].BeforeResponse = null;
            await peers.RequestDirect(context, token);
        }
        Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task New_failures_prune_dead_or_expired_cooldown_entries([Values] bool expired, CancellationToken token)
    {
        await using ExecutionPeers peers = new(3, snap1: true);
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("Unavailable."));
        await peers.Request(AllocationContexts.Snap, token);
        Assert.That(HistoryCooldowns(peers).Count, Is.EqualTo(1));
        if (expired) peers.Clock.Advance(TimeSpan.FromSeconds(15));
        else peers.Pool.RemovePeer(peers.Ordered[0].SyncPeer);
        peers.Ordered[1].BeforeResponse = static (_, _) => Task.FromException(new IOException("Unavailable."));

        await peers.Request(AllocationContexts.Snap, token);

        Assert.That(HistoryCooldowns(peers).Count, Is.EqualTo(1));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Healthy_rotating_hedges_are_not_cooled_or_evicted(CancellationToken token)
    {
        await using ExecutionPeers peers = new(30, snap1: true);
        await peers.Request(AllocationContexts.Snap, token);
        TaskCompletionSource partnerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, stopping) => partnerStarted.Task.WaitAsync(stopping);
        foreach (ExecutionPeer partner in peers.Ordered.Skip(1))
            partner.BeforeResponse = (_, stopping) =>
            {
                partnerStarted.TrySetResult();
                return Task.Delay(TimeSpan.FromMilliseconds(1), peers.Clock, stopping);
            };
        for (int i = 0; i < 3 * peers.Ordered.Length; i++)
        {
            partnerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await peers.Request(AllocationContexts.Snap, token);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
            Assert.That(peers.Counts(AllocationContexts.Snap).Skip(1), Has.All.GreaterThanOrEqualTo(3));
        }
        await RunSnapCapacityTickAsync(peers, 30, token);
        AssertSnapCapacityVictim(peers, -1);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task One_slow_valid_reply_does_not_remove_healthy_snap_capacity(
        [Values(AllocationContexts.Snap, AllocationContexts.Bodies, AllocationContexts.BlockAccessLists)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(32, snap1: true);
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.BeforeResponse = (_, stopping) => Task.Delay(TimeSpan.FromSeconds(9.5), peers.Clock, stopping);
        Task request = peers.Request(context, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(9.5));
        await request;

        Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        await RunSnapCapacityTickAsync(peers, 32, token);

        AssertSnapCapacityVictim(peers, -1);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Repeated_slow_proofs_rotate_only_when_snap_capacity_is_short([Values(1, 3)] int samples,
        [Values(8, 32)] int snapPeers, CancellationToken token)
    {
        await using ExecutionPeers peers = new(32, snap1: true);
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, samples, 9500, token);
        Assert.That(PreferredHistoryPeers(peers).ContainsKey(AllocationContexts.Snap), Is.EqualTo(samples < 3),
            "a slow supplier must lose preference and cannot immediately promote itself again");
        for (int i = snapPeers; i < peers.Ordered.Length; i++) peers.Ordered[i].SyncPeer.IsPriority = true;

        await RunSnapCapacityTickAsync(peers, snapPeers, token);

        AssertSnapCapacityVictim(peers, samples == 3 && snapPeers == 8 ? 0 : -1);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_fast_verified_reply_resets_the_suppliers_slow_sample_count(
        [Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        await ObserveRepliesAsync(peers, context, 2, 9500, token);
        peers.Ordered[0].BeforeResponse = null;
        await peers.Request(context, token);

        await ObserveRepliesAsync(peers, context, 1, 9500, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers)[context].SyncPeer, Is.SameAs(peers.Ordered[0].SyncPeer));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Slow_sample_accumulation_restarts_after_a_minute(
        [Values(40_999, 41_000, 41_001)] int pauseMilliseconds, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 2, 9500, token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(pauseMilliseconds));

        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 1, 9500, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers).ContainsKey(AllocationContexts.Snap), Is.EqualTo(pauseMilliseconds >= 41_000));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Slow_suppliers_remain_capacity_candidates_only_with_recent_samples(
        [Values(59_999, 60_000, 60_001)] int sampleAgeMilliseconds, CancellationToken token)
    {
        await using ExecutionPeers peers = new(32, snap1: true);
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 3, 9500, token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(sampleAgeMilliseconds - 29_000));
        for (int i = 8; i < peers.Ordered.Length; i++) peers.Ordered[i].SyncPeer.IsPriority = true;

        await RunSnapCapacityTickAsync(peers, 8, token);

        AssertSnapCapacityVictim(peers, sampleAgeMilliseconds < 60_000 ? 0 : -1);
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Verified_supplier_promotion_keeps_the_faster_eligible_peer([Values] bool challengerIsFaster, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        await ObserveRepliesAsync(peers, AllocationContexts.Headers, 1, challengerIsFaster ? 5 : 2, token);
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new ConcurrencyLimitReachedException("Temporarily busy."));
        peers.Ordered[1].BeforeResponse = (_, stopping) => Task.Delay(TimeSpan.FromMilliseconds(challengerIsFaster ? 2 : 5), peers.Clock, stopping);

        Task request = peers.Request(AllocationContexts.Headers, token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(challengerIsFaster ? 2 : 5));
        await request;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers)[AllocationContexts.Headers].SyncPeer,
                Is.SameAs(peers.Ordered[challengerIsFaster ? 1 : 0].SyncPeer));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_slow_preferred_supplier_cannot_block_an_eligible_replacement(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 3, 9500, token);
        PreferredHistoryPeers(peers)[AllocationContexts.Snap] = peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!;
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new ConcurrencyLimitReachedException("Temporarily busy."));
        peers.Ordered[1].BeforeResponse = (_, stopping) => Task.Delay(TimeSpan.FromMilliseconds(9800), peers.Clock, stopping);

        Task request = peers.Request(AllocationContexts.Snap, token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(9800));
        await request;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PreferredHistoryPeers(peers)[AllocationContexts.Snap].SyncPeer, Is.SameAs(peers.Ordered[1].SyncPeer));
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_capacity_evicts_the_slower_of_its_unhealthy_candidates(CancellationToken token)
    {
        await using ExecutionPeers peers = new(32, snap1: true);
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 3, 8000, token);
        PreferredHistoryPeers(peers)[AllocationContexts.Snap] = peers.Pool.GetPeer(peers.Ordered[1].SyncPeer.Node)!;
        await ObserveRepliesAsync(peers, AllocationContexts.Snap, 3, 9500, token, supplier: 1);
        for (int i = 8; i < peers.Ordered.Length; i++) peers.Ordered[i].SyncPeer.IsPriority = true;

        await RunSnapCapacityTickAsync(peers, 8, token);

        AssertSnapCapacityVictim(peers, 1);
    }

    private static async Task ObserveRepliesAsync(ExecutionPeers peers, AllocationContexts context, int count,
        int milliseconds, CancellationToken token, int supplier = 0)
    {
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.BeforeResponse = static (_, stopping) => Task.Delay(Timeout.Infinite, stopping);
        peers.Ordered[supplier].BeforeResponse = (_, stopping) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds), peers.Clock, stopping);
        for (int i = 0; i < count; i++)
        {
            Task request = peers.Request(context, token);
            peers.Clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            await request;
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_range_advertisements_follow_the_authenticated_head([Values(68, 69, 71)] byte version,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, ethVersion: version);
        ISyncServer server = Services(peers.Transport).Resolve<ISyncServer>();
        Assert.That(server.LowestBlock, Is.Zero);
        peers.Ordered[0].SyncPeer.ClearReceivedCalls();

        peers.Transport.UpdateHead(peers.Head, peers.Header.Timestamp);

        Assert.That(server.LowestBlock, Is.EqualTo(peers.Head.Number));
        peers.Ordered[0].SyncPeer.Received(version >= 69 ? 1 : 0).NotifyOfNewRange(
            Arg.Is<BlockHeader>(header => header.Number == peers.Head.Number && header.Hash == peers.Head.BlockHash),
            Arg.Is<BlockHeader>(header => header.Number == peers.Head.Number && header.Hash == peers.Head.BlockHash));
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Execution_peer_can_fetch_the_advertised_authenticated_headers([Values] bool includeHeader, [Values] bool republish,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        ExecutionPeerTransport.LightSyncServer server =
            (ExecutionPeerTransport.LightSyncServer)Services(peers.Transport).Resolve<ISyncServer>();
        BlockHeader previous = peers.Chain[^2];
        Hash256 previousHash = previous.Hash!;
        await peers.Transport.GetConsensusHeaderAsync(previousHash, token);
        peers.Transport.UpdateHead(new(1, previous.Number, previousHash, previous.StateRoot!), previous.Timestamp);

        Hash256 advertisedHash = peers.Head.BlockHash;
        if (includeHeader) await peers.Transport.GetConsensusHeaderAsync(advertisedHash, token);
        peers.Transport.UpdateHead(peers.Head, peers.Header.Timestamp);
        if (republish) server.UpdateHead(peers.Head with { Slot = peers.Head.Slot + 1 }, peers.Header.Timestamp);

        using IOwnedReadOnlyList<byte> advertised = server.FindHeadersRlp(advertisedHash, 1, 0, false);
        using IOwnedReadOnlyList<byte> prior = server.FindHeadersRlp(previousHash, 2, 0, true);
        using IOwnedReadOnlyList<byte> noHeaders = server.FindHeadersRlp(advertisedHash, 0, 0, false);
        using (Assert.EnterMultipleScope())
        {
            if (includeHeader) Assert.That(Keccak.Compute(advertised.AsSpan()), Is.EqualTo(advertisedHash));
            else Assert.That(advertised, Is.Empty);
            Assert.That(server.FindHash(peers.Head.Number), Is.EqualTo(includeHeader ? advertisedHash : null));
            Assert.That(server.FindHash(previous.Number), Is.EqualTo(previousHash));
            Assert.That(Keccak.Compute(prior.AsSpan()), Is.EqualTo(previousHash));
            Assert.That(noHeaders, Is.Empty);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Empty_bytecode_replies_preserve_the_supplier_and_do_not_populate_the_cache(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap1: true);
        peers.Ordered[0].SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out ISnapSyncPeer? snap);
        snap!.Configure().GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(0))));

        Assert.That(async () => await peers.Transport.GetCodeAsync(peers.SnapAccount, token), Throws.TypeOf<ExecutionDataUnavailableException>());
        Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        peers.Ordered[0].SyncPeer.DidNotReceive().Disconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        snap!.Configure().GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new ArrayPoolList<byte[]>([peers.SnapCode]))));
        Assert.That(await peers.Transport.GetCodeAsync(peers.SnapAccount, token), Is.EqualTo(peers.SnapCode));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bytecode_above_one_mebibyte_is_not_admitted_even_when_its_hash_matches(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: true);
        peers.SetSnapState(42, 123, new byte[1024 * 1024 + 1]);

        Task<byte[]> code = peers.Transport.GetCodeAsync(peers.SnapAccount, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(31));

        Assert.That(async () => await code, Throws.TypeOf<RpcException>());
        foreach (ExecutionPeer peer in peers.Ordered) peer.SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Snap_absence_remains_unavailable_while_BAL_absence_is_unsupported(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, ethVersion: 69);
        Task request = peers.Request(AllocationContexts.Snap, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(30));
        RpcException unavailable = (await Assert.ThrowsAsync<RpcException>(async () => await request))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unavailable.Code, Is.EqualTo(-32000));
            Assert.That(unavailable.Message, Is.EqualTo("No execution peer supplied a valid SNAP proof for the selected verified state."));
            Assert.That(peers.Transport.SnapPeerCount, Is.Zero);
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 0 }));
        }
        Assert.That(async () => await peers.Request(AllocationContexts.BlockAccessLists, token), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_requests_reuse_an_authenticated_peer_after_a_failed_prefix(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(3, snap1: context == AllocationContexts.Snap);
        peers.Ordered[0].BeforeResponse = (_, _) => Task.FromException(new IOException("Unavailable data."));
        peers.Ordered[1].BeforeResponse = (_, _) => Task.FromException(new IOException("Unavailable data."));

        await peers.Request(context, token);
        await peers.Request(context, token);

        if (context is AllocationContexts.Bodies or AllocationContexts.Receipts)
        {
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1, 1 }));
            await peers.RequestPayload(context, 1, token);
        }
        Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1, 2 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bulk_requests_use_the_secondary_only_if_the_primary_is_unusable_before_the_grace(
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists)] AllocationContexts context,
        [Values] bool unavailable, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, stopping) =>
        {
            await release.Task.WaitAsync(stopping);
            if (unavailable) throw new ExecutionDataUnavailableException("The primary has no requested data.");
        };
        Task request = peers.Request(context, token);
        try
        {
            peers.Clock.Advance(BulkHedgeDelay - TimeSpan.FromTicks(1));
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 0 }));

            release.SetResult();
            await request.WaitAsync(token);
            peers.Clock.Advance(TimeSpan.FromTicks(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, unavailable ? 1 : 0 }));
                Assert.That(peers.Clock.ActiveTimerCount, Is.Zero);
            }
        }
        finally
        {
            release.TrySetResult();
            await request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Missing_block_payload_refreshes_supplier_selection_once(
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts)] AllocationContexts context,
        [Values] bool becomesAvailable, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        int attempts = 0;
        peers.Ordered[0].BeforeResponse = (_, _) =>
            Interlocked.Increment(ref attempts) == 1 || !becomesAvailable
                ? Task.FromException(new ExecutionDataUnavailableException("The block payload is unavailable."))
                : Task.CompletedTask;

        Task request = peers.Request(context, token);
        peers.Clock.Advance(TimeSpan.FromMilliseconds(999));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.IsCompleted, Is.False);
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1 }));
        }

        peers.Clock.Advance(TimeSpan.FromMilliseconds(1));
        if (becomesAvailable)
            await request.WaitAsync(token);
        else
            Assert.That(async () => await request.WaitAsync(token), Throws.TypeOf<ExecutionDataUnavailableException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 2 }));
            Assert.That(peers.Clock.ActiveTimerCount, Is.Zero);
            Assert.That(HistoryCooldowns(peers).Count, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Missing_block_payload_remains_unavailable_when_retry_deadline_expires(
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts)] AllocationContexts context,
        [Values] bool retryStarts, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        ExecutionPeer peer = peers.Ordered[0];
        ExecutionDataUnavailableException missing = new("The block payload is unavailable.");
        TaskCompletionSource retryScheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        peer.BeforeResponse = (_, stopping) =>
        {
            if (Interlocked.Increment(ref attempts) != 1) return Task.Delay(Timeout.InfiniteTimeSpan, stopping);
            peers.Clock.AfterNextTimer = retryScheduled.SetResult;
            return Task.FromException(missing);
        };
        peers.Pool.RemovePeer(peer.SyncPeer);

        Task request = peers.Request(context, token);
        peers.Clock.Advance(TimeSpan.FromSeconds(retryStarts ? 27 : 28));
        peers.Pool.AddPeer(peer.SyncPeer);
        peers.Clock.Advance(TimeSpan.FromSeconds(1));
        await peers.Started.Reader.ReadAsync(token);
        await retryScheduled.Task.WaitAsync(token);

        peers.Clock.Advance(TimeSpan.FromSeconds(1));
        if (retryStarts)
        {
            await peers.Started.Reader.ReadAsync(token);
            peers.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.That(async () => await request.WaitAsync(token),
            Throws.TypeOf<ExecutionDataUnavailableException>().With.Message.EqualTo(missing.Message));
        Assert.That(attempts, Is.EqualTo(retryStarts ? 2 : 1));
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Bulk_replacement_uses_the_remaining_round_grace(CancellationToken token)
    {
        await using ExecutionPeers peers = new(3);
        TaskCompletionSource failPrimary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, stopping) =>
        {
            await failPrimary.Task.WaitAsync(stopping);
            throw new ExecutionDataUnavailableException("The primary has no requested data.");
        };
        peers.Ordered[1].BeforeResponse = static (_, stopping) => Task.Delay(Timeout.Infinite, stopping);

        Task request = peers.Request(AllocationContexts.Bodies, token);
        await peers.Started.Reader.ReadAsync(token);
        peers.Clock.Advance(BulkHedgeDelay - TimeSpan.FromMilliseconds(10));
        failPrimary.SetResult();
        await peers.Started.Reader.ReadAsync(token);
        Assert.That(peers.Counts(AllocationContexts.Bodies), Is.EqualTo(new[] { 1, 1, 0 }));

        peers.Clock.Advance(TimeSpan.FromMilliseconds(10));
        await request.WaitAsync(token);
        Assert.That(peers.Counts(AllocationContexts.Bodies), Is.EqualTo(new[] { 1, 1, 1 }));
    }

    private static readonly TimeSpan BulkHedgeDelay = TimeSpan.FromMilliseconds(250);

    private static TimeSpan GetHedgeDelay(AllocationContexts context) =>
        context is AllocationContexts.Bodies or AllocationContexts.Receipts or AllocationContexts.BlockAccessLists
            ? BulkHedgeDelay : TimeSpan.Zero;

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_hedges_stalled_peers_without_cooling_the_canceled_loser(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, cancellation) =>
        {
            try { await Task.Delay(Timeout.Infinite, cancellation); }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult();
                throw;
            }
        };

        Task request = peers.Request(context, token);
        TimeSpan hedgeDelay = GetHedgeDelay(context);
        if (hedgeDelay > TimeSpan.Zero)
        {
            peers.Clock.Advance(hedgeDelay - TimeSpan.FromTicks(1));
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 0 }));
            peers.Clock.Advance(TimeSpan.FromTicks(1));
        }
        await request.WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(canceled.Task.IsCompletedSuccessfully, Is.True, "The losing attempt must finish cancellation before the request returns.");
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(peers.Clock.GetTimestamp(), Is.EqualTo(hedgeDelay.Ticks), "a healthy hedge must complete before the stalled peer times out");
        }

        peers.Pool.RemovePeer(peers.Ordered[1].SyncPeer);
        peers.Ordered[0].BeforeResponse = null;
        if (context is AllocationContexts.Bodies or AllocationContexts.Receipts)
            await peers.RequestPayload(context, 1, token);
        else await peers.Request(context, token);

        Assert.That(peers.Counts(context), Is.EqualTo(new[] { 2, 1 }), "canceling the losing attempt must not cool a healthy peer");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_hedges_at_most_two_peers_per_logical_request(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(3, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.BeforeResponse = (_, cancellation) => release.Task.WaitAsync(cancellation);
        Task request = peers.Request(context, token);
        try
        {
            peers.Clock.Advance(GetHedgeDelay(context));
            await peers.Started.Reader.ReadAsync(token);
            await peers.Started.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.IsCompleted, Is.False);
                Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1, 0 }));
            }
            release.SetResult();
            await request;
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1, 0 }));
        }
        finally
        {
            release.TrySetResult();
            await request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_hedged_success_joins_and_disposes_a_late_raw_response(
        [Values(AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, cancellation) =>
        {
            using CancellationTokenRegistration registration = cancellation.Register(() => canceled.TrySetResult());
            await release.Task;
        };
        Task request = peers.Request(context, token);
        try
        {
            peers.Clock.Advance(GetHedgeDelay(context));
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.IsCompleted, Is.False, "the request owns its losing raw response until that attempt unwinds");
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.Zero);
                Assert.That(peers.Ordered[1].ResponsesDisposed, Is.EqualTo(1));
                if (context == AllocationContexts.Receipts)
                    Assert.That(Services(peers.Transport).Resolve<ISyncServer>().FindHeader(peers.Header.Hash!), Is.Not.Null,
                        "receipt paging context remains available until both attempts finish");
            }
            release.SetResult();
            await request;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Ordered.Select(peer => peer.ResponsesDisposed), Is.All.EqualTo(1));
                Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1 }));
                if (context == AllocationContexts.Receipts)
                    Assert.That(Services(peers.Transport).Resolve<ISyncServer>().FindHeader(peers.Header.Hash!), Is.Null);
            }
        }
        finally
        {
            release.TrySetResult();
            await request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_late_success_retains_an_eligible_preferred_peer(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        [Values] bool uninitialized, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, cancellation) => release.Task.WaitAsync(cancellation);
        peers.Ordered[1].SyncPeer.IsInitialized = false;
        Task Request(int identity) => context is AllocationContexts.Bodies or AllocationContexts.Receipts
            ? peers.RequestPayload(context, identity, token) : peers.Request(context, token);
        Task earlier = Request(1);
        try
        {
            Assert.That(await peers.Started.Reader.ReadAsync(token), Is.SameAs(peers.Ordered[0]));
            peers.Ordered[1].SyncPeer.IsInitialized = true;
            peers.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await Request(2);
            Assert.That(await peers.Started.Reader.ReadAsync(token), Is.SameAs(peers.Ordered[1]));
            if (uninitialized) peers.Ordered[1].SyncPeer.IsInitialized = false;
            peers.Clock.Advance(TimeSpan.FromMilliseconds(1));
            release.SetResult();
            await earlier;
            if (uninitialized) peers.Ordered[1].SyncPeer.IsInitialized = true;

            await Request(3);

            Assert.That(peers.Counts(context), Is.EqualTo(uninitialized ? new[] { 2, 1 } : new[] { 1, 2 }));
        }
        finally
        {
            release.TrySetResult();
            await earlier.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_requests_reach_a_healthy_peer_across_overall_deadlines(
        [Values(3, 7, 15)] int slowPeers, [Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(slowPeers + 1, snap1: context == AllocationContexts.Snap);
        foreach (ExecutionPeer peer in peers.Ordered.Take(slowPeers))
            peer.BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation);
        bool supplied = false;
        for (int budget = 0; budget <= slowPeers / 3 && !supplied; budget++)
        {
            using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task request = peers.Request(context, caller.Token);
            try
            {
                for (int attempt = 0; attempt < 3 && !request.IsCompleted; attempt++)
                {
                    bool reachedHealthyPeer = false;
                    for (int hedge = 0; hedge < 2; hedge++)
                    {
                        using CancellationTokenSource reading = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
                        Task<ExecutionPeer> started = peers.Started.Reader.ReadAsync(reading.Token).AsTask();
                        if (await Task.WhenAny(request, started) == request)
                        {
                            reading.Cancel();
                            await ((Task)started).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            reachedHealthyPeer = true;
                            break;
                        }
                        if (ReferenceEquals(await started, peers.Ordered[^1]))
                        {
                            reachedHealthyPeer = true;
                            break;
                        }
                    }
                    if (reachedHealthyPeer) break;
                    peers.Clock.Advance(TimeSpan.FromSeconds(10));
                }
                try
                {
                    await request;
                    supplied = true;
                }
                catch (RpcException exception) { TestContext.Out.WriteLine($"Request budget {budget + 1}: {exception.Message}"); }
            }
            finally
            {
                caller.Cancel();
                await request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(supplied, Is.True, "authenticated healthy data must be reached within a bounded pool sweep");
            Assert.That(peers.Counts(context)[^1], Is.EqualTo(1));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_overall_deadline_does_not_cool_the_interrupted_peer([Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(5, snap1: context == AllocationContexts.Snap);
        foreach (ExecutionPeer peer in peers.Ordered)
            peer.BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation);
        Task request = peers.Request(context, token);
        for (int i = 0; i < 3; i++)
        {
            for (int hedge = 0; hedge < Math.Min(2, 5 - 2 * i); hedge++)
                await peers.Started.Reader.ReadAsync(token);
            peers.Clock.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.That(async () => await request, Throws.TypeOf<RpcException>());
        foreach (ExecutionPeer peer in peers.Ordered.Take(4)) peers.Pool.RemovePeer(peer.SyncPeer);
        peers.Ordered[4].BeforeResponse = null;

        await peers.Request(context, token);

        Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1, 1, 1, 2 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_cursor_wraps_after_the_last_peer([Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("Temporarily unavailable."));
        peers.Ordered[1].BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task request = peers.Request(context, caller.Token);
        await peers.Started.Reader.ReadAsync(token);
        await peers.Started.Reader.ReadAsync(token);
        caller.Cancel();
        Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
        peers.Ordered[0].BeforeResponse = null;
        peers.Clock.Advance(TimeSpan.FromSeconds(60));

        await peers.Request(context, token);

        Assert.That(peers.Counts(context), Is.EqualTo(new[] { 2, 1 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_failures_are_scoped_to_the_requested_data(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        peers.Ordered[0].BeforeResponse = (context, _) => context == AllocationContexts.Receipts
            ? Task.FromException(new IOException("Receipts were pruned.")) : Task.CompletedTask;

        await peers.Request(AllocationContexts.Receipts, token);
        await peers.Request(AllocationContexts.Headers, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(AllocationContexts.Receipts), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 0 }));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_cooldown_expires_and_removed_preferred_peers_are_replaced(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        [Values] bool reconnect, CancellationToken token)
    {
        await using ExecutionPeers peers = new(3, snap1: context == AllocationContexts.Snap, collidingIds: true);
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("Temporarily unavailable."));
        await peers.Request(context, token);
        PeerInfo cooled = peers.Pool.GetPeer(peers.Ordered[0].SyncPeer.Node)!;
        PeerInfo previous = peers.Pool.GetPeer(peers.Ordered[1].SyncPeer.Node)!;
        MethodInfo isCooling = typeof(ExecutionPeerTransport).GetMethod("IsCooling", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That(isCooling.Invoke(peers.Transport, [cooled, context]), Is.True);
        peers.Pool.RemovePeer(peers.Ordered[1].SyncPeer);
        if (reconnect) peers.Pool.AddPeer(peers.Ordered[1].SyncPeer);
        peers.Ordered[0].BeforeResponse = null;
        peers.Clock.Advance(TimeSpan.FromSeconds(60));
        Assert.That(isCooling.Invoke(peers.Transport, [cooled, context]), Is.False);
        PeerInfo expected = peers.Pool.InitializedPeers.First();
        int[] counts = [1, 1, 0];
        counts[Array.FindIndex(peers.Ordered, peer => ReferenceEquals(peer.SyncPeer, expected.SyncPeer))] += 2;

        if (context is AllocationContexts.Bodies or AllocationContexts.Receipts)
        {
            await peers.RequestPayload(context, 1, token);
            await peers.RequestPayload(context, 2, token);
        }
        else
        {
            await peers.Request(context, token);
            await peers.Request(context, token);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(context), Is.EqualTo(counts));
            Assert.That(PreferredHistoryPeers(peers)[context], Is.SameAs(expected));
            Assert.That(PreferredHistoryPeers(peers)[context], Is.Not.SameAs(previous));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_local_request_capacity_does_not_cool_the_peer([Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new ConcurrencyLimitReachedException("Local request limit."));
        await peers.Request(context, token);
        peers.Pool.RemovePeer(peers.Ordered[1].SyncPeer);
        peers.Ordered[0].BeforeResponse = null;

        await peers.Request(context, token);

        Assert.That(peers.Counts(context), Is.EqualTo(new[] { 2, 1 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_caller_cancellation_does_not_cool_the_peer([Values] bool queued, [Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        int limit = context == AllocationContexts.Snap ? 8 : 4;
        await using ExecutionPeers peers = new(1, snap1: context == AllocationContexts.Snap);
        peers.Ordered[0].BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task[] active = queued ? Enumerable.Range(0, limit).Select(_ => peers.RequestDirect(context, caller.Token)).ToArray() : [];
        foreach (Task _ in active) await peers.Started.Reader.ReadAsync(token);
        using CancellationTokenSource cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task request = peers.RequestDirect(context, cancelled.Token);
        if (!queued) await peers.Started.Reader.ReadAsync(token);
        cancelled.Cancel();
        Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
        caller.Cancel();
        foreach (Task running in active) Assert.That(async () => await running, Throws.InstanceOf<OperationCanceledException>());
        peers.Ordered[0].BeforeResponse = null;

        await peers.RequestDirect(context, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(context), Is.EqualTo(queued ? new[] { limit + 1 } : new[] { 2 }));
            Assert.That(peers.Pool.AllPeers.Single().SleepingContexts, Is.EqualTo(AllocationContexts.None));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Peer_shutdown_cancels_active_and_queued_requests([Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        int limit = context == AllocationContexts.Snap ? 8 : 4;
        ExecutionPeers peers = new(1, snap1: context == AllocationContexts.Snap);
        try
        {
            peers.Ordered[0].BeforeResponse = static (_, cancellation) => Task.Delay(Timeout.Infinite, cancellation);
            Task[] requests = Enumerable.Range(0, limit + 1).Select(_ => peers.RequestDirect(context, token)).ToArray();
            for (int i = 0; i < limit; i++) await peers.Started.Reader.ReadAsync(token);
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { limit }), "the next request waits for its protocol request slot");

            await peers.DisposeAsync();

            foreach (Task request in requests) Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
        }
        finally { await peers.DisposeAsync(); }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Peer_queued_request_runs_after_capacity_is_released([Values(AllocationContexts.Headers, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        int limit = context == AllocationContexts.Snap ? 8 : 4;
        await using ExecutionPeers peers = new(1, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, cancellation) => release.Task.WaitAsync(cancellation);
        Task[] requests = Enumerable.Range(0, limit + 1).Select(_ => peers.RequestDirect(context, token)).ToArray();
        for (int i = 0; i < limit; i++) await peers.Started.Reader.ReadAsync(token);
        Assert.That(peers.Counts(context), Is.EqualTo(new[] { limit }));

        release.SetResult();
        await Task.WhenAll(requests);

        Assert.That(peers.Counts(context), Is.EqualTo(new[] { limit + 1 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Peer_shutdown_waits_for_active_requests_to_unwind([Values] bool returnsResponse, [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Snap)] AllocationContexts context, CancellationToken token)
    {
        ExecutionPeers peers = new(context == AllocationContexts.Bodies ? 2 : 1, snap1: context == AllocationContexts.Snap);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = async (_, cancellation) =>
        {
            using CancellationTokenRegistration registration = cancellation.Register(() => cancelled.TrySetResult());
            try
            {
                if (returnsResponse) await release.Task;
                else await Task.Delay(Timeout.Infinite, cancellation);
            }
            finally { await release.Task; }
        };
        Task request = peers.Request(context, token);
        Task? shutdown = null;
        try
        {
            await peers.Started.Reader.ReadAsync(token);
            shutdown = peers.DisposeAsync().AsTask();
            await cancelled.Task.WaitAsync(token);
            Assert.That(shutdown.IsCompleted, Is.False, "the request still owns the execution permit");
            release.SetResult();
            Assert.That(async () => await request, Throws.InstanceOf<OperationCanceledException>());
            await shutdown;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(returnsResponse && context != AllocationContexts.Headers ? 1 : 0));
                Assert.That(peers.Counts(context), Is.EqualTo(context == AllocationContexts.Bodies ? new[] { 1, 0 } : new[] { 1 }));
            }
        }
        finally
        {
            release.TrySetResult();
            await request.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (shutdown is not null) await shutdown;
            else await peers.DisposeAsync();
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_BAL_capabilities_and_cooling_remain_distinct([Values] bool snap2, [Values] bool supported, CancellationToken token)
    {
        await using ExecutionPeers peers = new(1, snap2: snap2 && supported, ethVersion: supported && !snap2 ? (byte)71 : (byte)69);
        if (!supported)
        {
            Assert.That(async () => await peers.Request(AllocationContexts.BlockAccessLists, token), Throws.TypeOf<NotSupportedException>());
            Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(new[] { 0 }));
            return;
        }
        peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new InvalidDataException("Invalid BAL."));
        Task cooling = peers.Request(AllocationContexts.BlockAccessLists, token);
        await peers.Started.Reader.ReadAsync(token);
        peers.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.That(async () => await cooling, Throws.TypeOf<RpcException>());
        Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(new[] { 1 }));
        peers.Clock.Advance(TimeSpan.FromSeconds(30));
        peers.Ordered[0].BeforeResponse = null;

        await peers.Request(AllocationContexts.BlockAccessLists, token);

        Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(new[] { 2 }));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_ancestor_retries_dispose_rejected_pages([Values] bool brokenAncestry, CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        peers.Ordered[0].InvalidAncestors = brokenAncestry;
        peers.Ordered[0].MissingAncestors = !brokenAncestry;

        Hash256[] hashes = await peers.Transport.GetAncestorHashesAsync(peers.Head, 0, token);
        await peers.Request(AllocationContexts.Headers, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes, Is.EqualTo(peers.Chain.Select(header => header.Hash)));
            Assert.That(peers.Counts(AllocationContexts.Headers), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
            Assert.That(peers.Ordered[1].ResponsesDisposed, Is.EqualTo(1));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Execution_rejects_invalid_authenticated_data_before_preferring_the_peer(
        [Values(AllocationContexts.Headers, AllocationContexts.Bodies, AllocationContexts.Receipts, AllocationContexts.BlockAccessLists, AllocationContexts.Snap)] AllocationContexts context,
        CancellationToken token)
    {
        await using ExecutionPeers peers = new(2, snap1: context == AllocationContexts.Snap);
        peers.Ordered[0].InvalidData = true;

        await peers.Request(context, token);
        await peers.Request(context, token);

        if (context is AllocationContexts.Bodies or AllocationContexts.Receipts)
        {
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 1 }));
            await peers.RequestPayload(context, 1, token);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Counts(context), Is.EqualTo(new[] { 1, 2 }));
            if (context != AllocationContexts.Headers)
                Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Light_client_snap_factory_answers_unavailable_without_losing_outbound_queries(
        [Values(1, 2)] int version,
        [Values(0, 2, 4)] int requestType)
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        using SnapSession peer = new(Services(transport), version);
        using StorageRange storage = new()
        {
            RootHash = Hash256.Zero,
            Accounts = new ArrayPoolList<PathWithAccount>(1) { new(Keccak.Zero.ValueHash256, AccountStruct.TotallyEmpty) },
        };
        using P2PMessage request = requestType switch
        {
            0 => new GetAccountRangeMessage { RequestId = 42, AccountRange = new(Hash256.Zero, Keccak.Zero.ValueHash256), ResponseBytes = 1024 },
            2 => new GetStorageRangeMessage { RequestId = 42, StorageRange = storage.Copy(), ResponseBytes = 1024 },
            _ => new GetByteCodesMessage { RequestId = 42, Hashes = new ArrayPoolList<ValueHash256>(1) { Keccak.Zero.ValueHash256 }, Bytes = 1024 },
        };

        byte[] expected = requestType == 4 ? [0xc2, 42, 0xc0] : [0xc3, 42, 0xc0, 0xc0];
        await peer.AssertUnavailableThenQueryAsync(request, expected);
    }

    [Test]
    public async Task Light_client_snap1_factory_answers_unavailable_trie_nodes()
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        using SnapSession peer = new(Services(transport), 1);
        using GetTrieNodesMessage request = new()
        {
            RequestId = 42,
            RootHash = Hash256.Zero,
            Paths = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = [[0x11]] }]),
            Bytes = 1024,
        };

        await peer.AssertUnavailableThenQueryAsync(request, [0xc2, 42, 0xc0]);
    }

    [Test]
    public async Task Light_client_snap2_factory_preserves_positional_unavailable_bal_entries(
        [Values(0L, 1L, 2L, 3L, long.MaxValue)] long byteLimit)
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        using SnapSession peer = new(Services(transport), 2);
        using GetBlockAccessListsMessage request = new()
        {
            RequestId = 42,
            BlockHashes = new ArrayPoolList<ValueHash256>(3) { Keccak.Zero.ValueHash256, Keccak.Compute("second").ValueHash256, Keccak.Compute("third").ValueHash256 },
            Bytes = byteLimit,
        };
        int count = (int)Math.Min(3, byteLimit);
        byte[] expected = new byte[3 + count];
        expected[0] = (byte)(0xc2 + count);
        expected[1] = 42;
        expected[2] = (byte)(0xc0 + count);
        expected.AsSpan(3).Fill(0x80);

        await peer.AssertUnavailableThenQueryAsync(request, expected);
    }

    [Test]
    public async Task Light_client_snap2_factory_answers_empty_bal_hash_list()
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        using SnapSession peer = new(Services(transport), 2);
        using GetBlockAccessListsMessage request = new()
        {
            RequestId = 42,
            BlockHashes = IOwnedReadOnlyList<ValueHash256>.Empty,
            Bytes = 1024,
        };

        await peer.AssertUnavailableThenQueryAsync(request, [0xc2, 42, 0xc0]);
    }

    [Test]
    public async Task Light_client_snap_bal_unavailable_prefix_respects_budget_and_cancellation(
        [Values(-1L, 0L, 1L, 2L, 3L, long.MaxValue)] long byteLimit,
        [Values] bool canceled)
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        ISnapServer server = Services(transport).Resolve<ISnapServer>();
        using CancellationTokenSource stop = new();
        if (canceled) stop.Cancel();
        using IByteArrayList result = server.GetBlockAccessLists([Keccak.Zero.ValueHash256, Keccak.Zero.ValueHash256, Keccak.Zero.ValueHash256], byteLimit, stop.Token);

        Assert.That(result.Count, Is.EqualTo(canceled ? 0 : Math.Clamp(byteLimit, 0, 3)));
        for (int i = 0; i < result.Count; i++) Assert.That(result[i].IsEmpty, Is.True);
    }

    [Test]
    public async Task Light_client_snap_bal_response_has_a_hard_allocation_bound()
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        IReadOnlyList<ValueHash256> hashes = Substitute.For<IReadOnlyList<ValueHash256>>();
        hashes.Count.Returns((int)ISnapStateServer.HardResponseByteLimit + 1);

        using IByteArrayList result = Services(transport).Resolve<ISnapServer>()
            .GetBlockAccessLists(hashes, long.MaxValue, CancellationToken.None);

        Assert.That(result.Count, Is.EqualTo(ISnapStateServer.HardResponseByteLimit));
        Assert.That(result[^1].IsEmpty, Is.True);
    }

    [Test]
    public async Task Light_client_snap_hello_download_capabilities_do_not_advertise_enr_serving()
    {
        await using ExecutionPeerTransport transport = SnapTransport();
        IContainer services = Services(transport);
        SnapEnrAdvertisement enr = services.Resolve<SnapEnrAdvertisement>();
        IProtocolsManager manager = services.Resolve<IProtocolsManager>();
        Capability[] capabilities = (Capability[])typeof(ProtocolsManager)
            .GetMethod("GetAdvertisedCapabilities", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null)!;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(NoopSnapServer.Instance.CanServe, Is.False);
        Assert.That(services.Resolve<ISyncConfig>().SnapServingEnabled, Is.False);
        Assert.That(enr.ServesSnap, Is.False);
        Assert.That(enr.ServesSnap2, Is.False);
        Assert.That(capabilities, Does.Contain(new Capability(Protocol.Snap, 1)));
        Assert.That(capabilities, Does.Contain(new Capability(Protocol.Snap, 2)));
        Assert.That(capabilities.Where(capability => capability.ProtocolCode == Protocol.Eth).Select(capability => capability.Version),
            Is.EquivalentTo(new[] { 68, 69, 70, 71, 72 }));
    }

    private static ExecutionPeerTransport SnapTransport() => new("sepolia", Nethermind.Logging.LimboLogs.Instance,
        new VerifiedHead(0, 0, KnownHashes.SepoliaGenesis, Hash256.Zero), 1_800_000_000);

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_batches_reserve_only_missing_hashes_and_keep_shared_owners(CancellationToken token)
    {
        await using PayloadCache<int> cache = new(static _ => 1024, token);
        Hash256[] hashes = Enumerable.Range(0, 4).Select(i => Keccak.Compute($"batch {i}")).ToArray();
        TaskCompletionSource<int> joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<int[]> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(await cache.GetAsync(hashes[0], _ => Task.FromResult(10), token), Is.EqualTo(10));
        Task<int> existing = cache.GetAsync(hashes[1], _ => joined.Task, token);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Hash256[]? owned = null;
        CancellationToken ownerToken = default;
        Task<int>[] Fetch(Hash256[] requested, CancellationToken stopping)
        {
            owned = requested;
            ownerToken = stopping;
            return requested.Select((_, index) => ReadAsync(index)).ToArray();
            async Task<int> ReadAsync(int index) => (await release.Task.WaitAsync(stopping))[index];
        }
        Task<int>[] batch = cache.GetManyAsync(hashes, Fetch, caller.Token);
        Task<int> survivor = cache.GetAsync(hashes[2], _ => throw new AssertionException("A batch owner must be shared."), token);
        try
        {
            Assert.That(owned, Is.EqualTo(hashes.Skip(2)));
            await caller.CancelAsync();
            foreach (Task<int> pending in batch.Skip(1))
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ownerToken.IsCancellationRequested, Is.False);
                Assert.That(survivor.IsCompleted, Is.False);
                Assert.That(existing.IsCompleted, Is.False);
            }
            joined.SetResult(20);
            release.SetResult([30, 40]);
            int survived = await survivor;
            int joinedResult = await existing;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(survived, Is.EqualTo(30));
                Assert.That(joinedResult, Is.EqualTo(20));
            }
            Task<int>[] warm = cache.GetManyAsync(hashes, (_, _) => throw new AssertionException("Warm batches must not download."), token);
            Assert.That(await Task.WhenAll(warm), Is.EqualTo(new[] { 10, 20, 30, 40 }));
        }
        finally
        {
            joined.TrySetResult(20);
            release.TrySetResult([30, 40]);
            await Task.WhenAll(batch.Cast<Task>().Append(existing).Append(survivor)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_batch_shutdown_joins_the_shared_download_before_disposal([Values] bool prefix, CancellationToken token)
    {
        PayloadCache<int> cache = new(static _ => 1024, token);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int[]> Fetch(Hash256[] hashes, CancellationToken stopping)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, stopping); }
            finally { canceled.TrySetResult(); await drain.Task; }
            return new int[hashes.Length];
        }
        Hash256[] hashes = Enumerable.Range(0, 4).Select(i => Keccak.Compute($"batch stop {i}")).ToArray();
        Task<int>[] batch = cache.GetManyAsync(hashes, (requested, stopping) =>
        {
            Task<int[]> download = Fetch(requested, stopping);
            return requested.Select((_, index) => prefix && index < 3 ? Task.FromResult(index) : ReadAsync(index)).ToArray();
            async Task<int> ReadAsync(int index) => (await download)[index];
        }, token);
        bool queuedStarted = false;
        Task<int> queued = prefix ? Task.FromResult(0) : cache.GetAsync(Keccak.Compute("fifth batch owner"), _ => { queuedStarted = true; return Task.FromResult(1); }, token);
        try
        {
            if (prefix) Assert.That(await Task.WhenAll(batch.Take(3)), Is.EqualTo(new[] { 0, 1, 2 }));
            Task stopping = cache.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(stopping.IsCompleted, Is.False, "All reserved per-hash owners must await batch unwind.");
                Assert.That(queuedStarted, Is.False);
            }
            drain.SetResult();
            await stopping;
            foreach (Task<int> pending in prefix ? batch.Skip(3) : batch.Append(queued))
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            drain.TrySetResult();
            await cache.DisposeAsync();
            await Task.WhenAll(batch.Cast<Task>().Append(queued)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_batch_retention_preserves_per_value_size_bounds(
        [Values(PayloadCache<int>.Capacity / 2, PayloadCache<int>.Capacity + 1)] long bytes, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(_ => bytes, token);
        Hash256[] hashes = [Keccak.Compute("bounded batch0"), Keccak.Compute("bounded batch1")];
        int fetches = 0;
        Task<int>[] Fetch(Hash256[] requested, CancellationToken stopping)
        {
            fetches++;
            return requested.Select((_, index) => Task.FromResult(index + 10)).ToArray();
        }
        int[] first = await Task.WhenAll(cache.GetManyAsync(hashes, Fetch, token));
        int[] second = await Task.WhenAll(cache.GetManyAsync(hashes, Fetch, token));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new[] { 10, 11 }));
            Assert.That(second, Is.EqualTo(new[] { 10, 11 }));
            Assert.That(fetches, Is.EqualTo(bytes > PayloadCache<int>.Capacity ? 2 : 1));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Payload_batch_factory_failures_release_reserved_owners([Values] bool synchronous, CancellationToken token)
    {
        await using PayloadCache<int> cache = new(static _ => 1024, token);
        Hash256[] hashes = Enumerable.Range(0, 4).Select(i => Keccak.Compute($"batch failure {i}")).ToArray();
        Task<int>[] Fail(Hash256[] requested, CancellationToken stopping)
        {
            if (synchronous) throw new InvalidDataException("Invalid receipt prefix.");
            return requested.Select(_ => Task.FromException<int>(new InvalidDataException("Invalid receipt prefix."))).ToArray();
        }
        Task<int>[] failed = cache.GetManyAsync(hashes, Fail, token);
        Assert.That(async () => await Task.WhenAll(failed), Throws.TypeOf<InvalidDataException>());
        int fetches = 0;
        Task<int>[] retry = cache.GetManyAsync(hashes, (requested, stopping) =>
        {
            fetches++;
            return requested.Select((_, index) => Task.FromResult(index)).ToArray();
        }, token);
        int[] completed = await Task.WhenAll(retry);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed, Is.EqualTo(new[] { 0, 1, 2, 3 }));
            Assert.That(fetches, Is.EqualTo(1));
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_batches_publish_verified_prefixes_before_a_held_or_unavailable_tail(
        [Values(68, 70)] int version, [Values] bool unavailable, CancellationToken token)
    {
        await using ReceiptPeers peers = new(false, version);
        peers.Primary.Respond = null;
        peers.Fallback.Respond = null;
        peers.Fallback.SyncPeer.IsInitialized = false;
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number => peers.AddBlock((ulong)number, true)).ToArray();
        Task<TxReceipt[]>[] pending = peers.Transport.GetReceiptsAsync(headers, token);
        try
        {
            if (version < 70)
            {
                for (int i = 0; i < 3; i++)
                {
                    ReceiptRequest first = await peers.Requests.Reader.ReadAsync(token);
                    Assert.That(first.Hashes, Is.EqualTo(new[] { headers[i].Hash }));
                    if (unavailable && i == 2) peers.Fallback.SyncPeer.IsInitialized = true;
                    peers.Reply(first);
                    await pending[i].WaitAsync(token);
                }
            }
            else
            {
                ReceiptRequest first = await peers.Requests.Reader.ReadAsync(token);
                Assert.That(first.Hashes, Is.EqualTo(headers.Select(header => header.Hash)));
                if (unavailable) peers.Fallback.SyncPeer.IsInitialized = true;
                first.Peer.Reply(first, first.Hashes.Take(3).Select(hash => peers.Blocks[hash].Receipts).ToArray(), false);
            }
            TxReceipt[][] prefix = await Task.WhenAll(pending.Take(3)).WaitAsync(token);
            ReceiptRequest tail = await peers.Requests.Reader.ReadAsync(token);
            Assert.That(tail.Hashes, Is.EqualTo(new[] { headers[3].Hash }));
            if (unavailable)
            {
                tail.Peer.Reply(tail, Array.Empty<TxReceipt[]>(), false);
                tail = await peers.Requests.Reader.ReadAsync(token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(tail.Peer, Is.SameAs(peers.Fallback));
                    Assert.That(tail.Hashes, Is.EqualTo(new[] { headers[3].Hash }));
                }
            }
            SemaphoreSlim bulk = (SemaphoreSlim)typeof(ExecutionPeerTransport)
                .GetField("_executionBulkRequests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(prefix.Select(receipts => receipts[0].Logs![0].Data[1]), Is.EqualTo(new byte[] { 100, 101, 102 }));
                Assert.That(headers.Take(3).All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
                Assert.That(peers.Server.FindHeader(headers[3].Hash!), Is.Not.Null);
                Assert.That(bulk.CurrentCount, Is.EqualTo(2), "The selected prefix must release its physical bulk lease before suffix work.");
                Assert.That(pending[3].IsCompleted, Is.False);
            }
            foreach (BlockHeader header in headers.Take(3))
                Assert.That(await peers.Transport.GetReceiptsAsync(header, token, 2), Has.Length.EqualTo(2));
            if (version == 70)
            {
                BlockHeader fifth = peers.AddBlock(104, true);
                Task<TxReceipt[]> refill = peers.Transport.GetReceiptsAsync(fifth, token);
                ReceiptRequest next = await peers.Requests.Reader.ReadAsync(token);
                Assert.That(next.Hashes, Is.EqualTo(new[] { fifth.Hash }));
                peers.Reply(next);
                TxReceipt[] replenished = await refill.WaitAsync(token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(replenished, Has.Length.EqualTo(2));
                    Assert.That(pending[3].IsCompleted, Is.False, "An available fifth block must not wait for the fourth block's held response.");
                }
            }
            peers.Reply(tail);
            TxReceipt[] last = await pending[3].WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(last, Has.Length.EqualTo(2));
                Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
            }
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)Task.WhenAll(pending)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Stopping_a_receipt_batch_preserves_completed_prefix_and_joins_its_last_owner(CancellationToken token)
    {
        await using ReceiptPeers peers = new(false);
        peers.Primary.Respond = null;
        peers.Fallback.SyncPeer.IsInitialized = false;
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number => peers.AddBlock((ulong)number, true)).ToArray();
        Task<TxReceipt[]>[] pending = peers.Transport.GetReceiptsAsync(headers, token);
        try
        {
            ReceiptRequest first = await peers.Requests.Reader.ReadAsync(token);
            first.Peer.Reply(first, first.Hashes.Take(3).Select(hash => peers.Blocks[hash].Receipts).ToArray(), false);
            await Task.WhenAll(pending.Take(3));
            ReceiptRequest tail = await peers.Requests.Reader.ReadAsync(token);
            Assert.That(tail.Hashes, Is.EqualTo(new[] { headers[3].Hash }));
            await peers.DisposeAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pending.Take(3).All(task => task.IsCompletedSuccessfully), Is.True);
                Assert.That(pending[3].IsCompleted, Is.True, "Shutdown must join the suffix coordinator's last reserved owner.");
                Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
                Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
            }
            Assert.That(async () => await pending[3], Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)Task.WhenAll(pending)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [TestCase(68, false)]
    [TestCase(69, false)]
    [TestCase(70, false)]
    [TestCase(70, true)]
    [TestCase(71, false)]
    [TestCase(71, true)]
    [TestCase(72, false)]
    [TestCase(72, true)]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_batches_authenticate_every_block_across_wire_prefixes(
        int version, bool partial, CancellationToken token)
    {
        await using ReceiptPeers peers = new(partial, version);
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number =>
            peers.AddBlock((ulong)number, true, number - 99, (ulong)(number - 99) * 21_000)).ToArray();
        TxReceipt[][] receipts = await Task.WhenAll(peers.Transport.GetReceiptsAsync(headers, token));
        for (int i = 0; i < headers.Length; i++)
        {
            Assert.That(receipts[i].Select(receipt => receipt.Logs![0].Data[1]), Is.All.EqualTo((byte)headers[i].Number));
            receipts[i][0].StatusCode = 0;
            TxReceipt[] cached = await peers.Transport.GetReceiptsAsync(headers[i], token, i + 1);
            Assert.That(cached[0].StatusCode, Is.EqualTo(1));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Primary.Requests.First().Hashes, Is.EqualTo(headers.Take(version < 70 ? 1 : 4).Select(header => header.Hash)));
            Assert.That(peers.Primary.Requests.SelectMany(request => request.Hashes).Distinct().Count(), Is.EqualTo(4));
            Assert.That(peers.Fallback.Requests, Is.Empty);
            Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
            Assert.That(peers.Sessions.Sum(peer => peer.BodyRequests), Is.Zero);
            Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
            Assert.That(peers.Sessions.Select(peer => peer.SyncPeer), Is.All.InstanceOf<Eth63ProtocolHandler>());
            foreach (ReceiptRequest request in peers.Primary.Requests)
                Assert.That(request.Limits, Is.EqualTo(request.Hashes.Select(hash =>
                    ExecutionPeerTransport.GetReceiptCountLimit(peers.Blocks[hash].Header,
                        peers.Transport.SpecProvider.GetSpec(peers.Blocks[hash].Header))!.Value)));
            if (partial) Assert.That(peers.Primary.Requests.Any(request => request.Offset == 1), Is.True);
            if (version < 70) Assert.That(peers.Primary.Requests, Has.Count.EqualTo(4));
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_batches_reject_invalid_middle_blocks_before_caching_or_credit(
        [Values(68, 70)] int version, [Values("root", "count", "type", "order", "empty")] string invalid, CancellationToken token)
    {
        await using ReceiptPeers peers = new(false, version);
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number => peers.AddBlock((ulong)number, true)).ToArray();
        bool? retryHadPreference = null;
        peers.Fallback.Respond = request =>
        {
            retryHadPreference ??= ((ConcurrentDictionary<AllocationContexts, PeerInfo>)typeof(ExecutionPeerTransport)
                .GetField("_preferredPeers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peers.Transport)!).ContainsKey(AllocationContexts.Receipts);
            peers.Reply(request);
        };
        peers.Primary.Respond = request =>
        {
            TxReceipt[][] blocks = request.Hashes.Select(hash => peers.Blocks[hash].Receipts).ToArray();
            if (version < 70 && request.Hash != headers[1].Hash)
            {
                peers.Reply(request);
                return;
            }
            int invalidIndex = version < 70 ? 0 : 1;
            if (invalid == "empty") blocks = [];
            else if (invalid == "order")
            {
                if (version < 70) blocks[0] = peers.Blocks[headers[2].Hash!].Receipts;
                else (blocks[0], blocks[1]) = (blocks[1], blocks[0]);
            }
            else if (invalid == "count") blocks[invalidIndex] = Enumerable.Repeat(blocks[invalidIndex][0],
                ExecutionPeerTransport.GetReceiptCountLimit(headers[1], peers.Transport.SpecProvider.GetSpec(headers[1]))!.Value + 1).ToArray();
            else blocks[invalidIndex] = [new(blocks[invalidIndex][0])
            {
                TxType = invalid == "type" ? TxType.EIP1559 : blocks[invalidIndex][0].TxType,
                Logs = invalid == "root" ? [new LogEntry(Address.Zero, [0xff], [])] : blocks[invalidIndex][0].Logs,
            }, blocks[invalidIndex][1]];
            try { request.Peer.Reply(request, blocks, false); }
            catch (SubprotocolException exception) { request.Peer.WireErrors.Enqueue(exception); }
        };
        TxReceipt[][] receipts = await Task.WhenAll(peers.Transport.GetReceiptsAsync(headers, token));
        for (int i = 0; i < headers.Length; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipts[i][0].Logs![0].Data, Is.EqualTo(new byte[] { 1, (byte)headers[i].Number }));
                Assert.That(receipts[i].Select(receipt => receipt.TxType), Is.EqualTo(peers.Blocks[headers[i].Hash!].Receipts.Select(receipt => receipt.TxType)));
            }
        }
        int wires = peers.Sessions.Sum(peer => peer.Requests.Count);
        foreach (BlockHeader header in headers) Assert.That(await peers.Transport.GetReceiptsAsync(header, token, 2), Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            if (version < 70)
            {
                Assert.That(peers.Fallback.Requests.Any(request => request.Hash == headers[1].Hash), Is.True);
                Assert.That(peers.Sessions.SelectMany(peer => peer.Requests).All(request => request.Hashes.Length == 1), Is.True);
            }
            else
            {
                Assert.That(peers.Fallback.Requests, Has.Count.EqualTo(1));
                Assert.That(retryHadPreference, Is.False, "An invalid multi-block response must not earn positive receipt preference.");
            }
            Assert.That(peers.Sessions.Sum(peer => peer.Requests.Count), Is.EqualTo(wires));
            if (invalid == "count") Assert.That(peers.Primary.WireErrors.Select(error => error.Message), Has.Some.Contains("exceeds the request"));
            Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
            Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Receipt_batch_waiter_cancellation_preserves_joined_blocks_and_the_header_lane(CancellationToken token)
    {
        await using ReceiptPeers peers = new(false);
        peers.Primary.Respond = null;
        peers.Fallback.SyncPeer.IsInitialized = false;
        BlockHeader[] headers = Enumerable.Range(100, 4).Select(number => peers.AddBlock((ulong)number, true)).ToArray();
        Task<TxReceipt[]> existing = peers.Transport.GetReceiptsAsync(headers[0], token);
        ReceiptRequest first = await peers.Requests.Reader.ReadAsync(token);
        using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<TxReceipt[]>[] batch = peers.Transport.GetReceiptsAsync(headers, caller.Token);
        ReceiptRequest window = await peers.Requests.Reader.ReadAsync(token);
        Task<TxReceipt[]>[] survivors = headers.Select(header => peers.Transport.GetReceiptsAsync(header, token, 2)).ToArray();
        try
        {
            BlockHeader retained = await peers.Transport.GetHeaderByHashAsync(headers[3].Hash!, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(window.Hashes, Is.EqualTo(headers.Skip(1).Select(header => header.Hash)));
                Assert.That(retained.Hash, Is.EqualTo(headers[3].Hash));
            }
            await caller.CancelAsync();
            foreach (Task<TxReceipt[]> pending in batch)
                Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is not null), Is.True);
            peers.Reply(first);
            peers.Reply(window);
            await Task.WhenAll(survivors);
            await existing;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peers.Primary.Requests, Has.Count.EqualTo(2));
                Assert.That(peers.Fallback.Requests, Is.Empty);
                Assert.That(headers.All(header => peers.Server.FindHeader(header.Hash!) is null), Is.True);
                Assert.That(peers.Sessions.All(peer => peer.BuffersReleased), Is.True);
            }
        }
        finally
        {
            await peers.DisposeAsync();
            await Task.WhenAll(batch.Cast<Task>().Concat(survivors).Append(existing)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [NonParallelizable]
    [CancelAfter(30_000)]
    public async Task Legacy_receipt_gaps_publish_the_first_block_before_reporting_a_weak_peer(
        [Values(68, 69)] int version, CancellationToken token)
    {
        TaskCompletionSource weakPeerReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Nethermind.Logging.InterfaceLogger sink = Substitute.For<Nethermind.Logging.InterfaceLogger>();
        sink.IsWarn.Returns(true);
        sink.When(logger => logger.Warn(Arg.Any<string>())).Do(call =>
        {
            if (call.Arg<string>().StartsWith("Execution Receipts peer ", StringComparison.Ordinal)) weakPeerReport.TrySetResult();
        });
        Nethermind.Logging.ILogManager logs = Substitute.For<Nethermind.Logging.ILogManager>();
        Nethermind.Logging.ILogger logger = new(sink);
        logs.GetClassLogger<ExecutionPeerTransport>().Returns(logger);
        await using ReceiptPeers peers = new(false, version, logs);
        peers.Fallback.SyncPeer.IsInitialized = false;
        peers.Fallback.Respond = null;
        BlockHeader[] headers = Enumerable.Range(100, 3).Select(number => peers.AddBlock((ulong)number, true, number - 99)).ToArray();
        TaskCompletionSource<ReceiptRequest> missing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Primary.Respond = request =>
        {
            if (request.Hashes.Length == 1 && request.Hash == headers[1].Hash)
            {
                missing.TrySetResult(request);
                return;
            }
            TxReceipt[][] available = request.Hashes.Where(hash => hash != headers[1].Hash)
                .Select(hash => peers.Blocks[hash].Receipts).ToArray();
            request.Peer.Reply(request, available, false);
        };
        Task<TxReceipt[]>[] pending = peers.Transport.GetReceiptsAsync(headers, token);
        try
        {
            Task winner = await Task.WhenAny(pending[0], weakPeerReport.Task).WaitAsync(token);
            Assert.That(winner, Is.SameAs(pending[0]), "A legal legacy reply that skips a missing block must not be positionally rejected before the first block is published.");
            TxReceipt[] first = await pending[0];
            ReceiptRequest held = await missing.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first[0].Logs![0].Data, Is.EqualTo(new byte[] { 1, 100 }));
                Assert.That(peers.Primary.Requests.First().Hashes, Is.EqualTo(new[] { headers[0].Hash }));
                Assert.That(held.Hashes, Is.EqualTo(new[] { headers[1].Hash }));
                Assert.That(weakPeerReport.Task.IsCompleted, Is.False);
                Assert.That(pending[1].IsCompleted, Is.False);
                Assert.That(pending[2].IsCompleted, Is.False);
                Assert.That(peers.Fallback.Requests, Is.Empty);
                Assert.That(peers.Server.FindHeader(headers[0].Hash!), Is.Null);
            }
            Assert.That(await peers.Transport.GetReceiptsAsync(headers[0], token, 1), Has.Length.EqualTo(1));
        }
        finally
        {
            await peers.DisposeAsync();
            await ((Task)Task.WhenAll(pending)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private readonly record struct ReceiptRequest(ReceiptPeer Peer, long Id, Hash256[] Hashes, long Offset, int[] Limits)
    {
        internal Hash256 Hash => Hashes[0];
    }

    private sealed class ReceiptPeers : IAsyncDisposable
    {
        private static readonly FieldInfo SoftLimit = typeof(SyncPeerProtocolHandlerBase)
            .GetField("SoftOutgoingMessageSizeLimit", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly ulong _softLimit = (ulong)SoftLimit.GetValue(null)!;
        private readonly ExecutionPeers _execution;
        private bool _disposed;
        internal ExecutionPeerTransport Transport => _execution.Transport;
        internal ISyncServer Server { get; }
        internal ISyncPeerPool Pool => _execution.Pool;
        internal Dictionary<Hash256, (BlockHeader Header, TxReceipt[] Receipts)> Blocks { get; } = [];
        internal Channel<ReceiptRequest> Requests { get; } = Channel.CreateUnbounded<ReceiptRequest>();
        internal ReceiptPeer[] Sessions { get; }
        internal ReceiptPeer Primary { get; }
        internal ReceiptPeer Fallback { get; }

        internal ReceiptPeers(bool paged, int version = 70, Nethermind.Logging.ILogManager? logs = null)
        {
            _execution = new(0, logs: logs);
            IContainer services = Services(Transport);
            Server = services.Resolve<ISyncServer>();
            BlockHeader initial = EmptyHeader();
            initial.Bloom = Bloom.Empty;
            initial.Hash = initial.CalculateHash();
            services.Resolve<IBlockTree>().Insert(initial, null, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
            Sessions = [new(this, services, initial, 1001, version), new(this, services, initial, 1002, version)];
            foreach (ReceiptPeer peer in Sessions) Pool.AddPeer(peer.SyncPeer);
            Primary = Sessions.Single(peer => ReferenceEquals(peer.SyncPeer, Pool.InitializedPeers.First().SyncPeer));
            Fallback = Sessions.Single(peer => !ReferenceEquals(peer, Primary));
            Primary.Paged = paged;
            foreach (ReceiptPeer peer in Sessions) peer.Respond = request => Reply(request);
            SoftLimit.SetValue(null, 75UL);
        }

        internal BlockHeader AddBlock(ulong number, bool distinct = false, int receiptCount = 2, ulong gasLimit = 1_000_000)
        {
            BlockHeader header = EmptyHeader();
            header.Number = number;
            header.GasLimit = gasLimit;
            header.GasUsed = (ulong)receiptCount * 21_000;
            TxReceipt[] receipts = Enumerable.Range(1, receiptCount).Select(index => new TxReceipt
            {
                StatusCode = 1,
                BlockNumber = number,
                GasUsedTotal = (ulong)index * 21_000,
                Logs = [new LogEntry(Address.Zero, distinct ? [(byte)index, (byte)number] : [(byte)index], [])],
            }).ToArray();
            foreach (TxReceipt receipt in receipts) receipt.Bloom = new Bloom(receipt.Logs);
            header.Bloom = new Bloom(receipts.SelectMany(receipt => receipt.Logs!).ToArray());
            header.TxRoot = TxTrie.CalculateRoot(Enumerable.Range(1, receiptCount).Select(index => new Transaction
            {
                Nonce = (ulong)index,
                To = Address.Zero,
                GasLimit = 30_000,
                GasPrice = 1,
            }).ToArray());
            header.ReceiptsRoot = ReceiptTrie.CalculateRoot(Transport.SpecProvider.GetSpec(header), receipts, new ReceiptMessageDecoder());
            header.Hash = header.CalculateHash();
            Blocks.Add(header.Hash!, (header, receipts));
            return header;
        }

        internal void Reply(ReceiptRequest request, TxReceipt[]? receipts = null)
        {
            if (receipts is not null)
            {
                bool partial = request.Peer.Paged && request.Offset == 0;
                request.Peer.Reply(request, partial ? [receipts[0]] : receipts.Skip(checked((int)request.Offset)).ToArray(), partial);
                return;
            }
            if (request.Peer.Paged && request.Offset == 0)
            {
                request.Peer.Reply(request, [Blocks[request.Hash].Receipts[0]], true);
                return;
            }
            TxReceipt[][] blocks = request.Hashes
                .Select((hash, index) => index == 0
                    ? Blocks[hash].Receipts.Skip(checked((int)request.Offset)).ToArray()
                    : Blocks[hash].Receipts).ToArray();
            request.Peer.Reply(request, blocks, false);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                ValueTask stopping = _execution.DisposeAsync();
                try
                {
                    foreach (ReceiptPeer peer in Sessions) peer.CompletePending();
                }
                finally { await stopping; }
            }
            finally
            {
                try
                {
                    foreach (ReceiptPeer peer in Sessions) peer.Dispose();
                }
                finally { SoftLimit.SetValue(null, _softLimit); }
            }
        }
    }

    private sealed class ReceiptPeer : IDisposable
    {
        private readonly ISession _session = Substitute.For<ISession>();
        private readonly IMessageSerializationService _serializer;
        private readonly IProtocolHandler _handler;
        private readonly ConcurrentDictionary<long, ReceiptRequest> _pending = new();
        private int _bodyRequests;
        private int _leases;
        internal ISyncPeer SyncPeer => (ISyncPeer)_handler;
        internal ConcurrentQueue<ReceiptRequest> Requests { get; } = new();
        internal ConcurrentQueue<Exception> WireErrors { get; } = new();
        internal Action<ReceiptRequest>? Respond;
        internal bool Paged;
        private readonly int _version;
        internal int BodyRequests => Volatile.Read(ref _bodyRequests);
        internal bool BuffersReleased => Volatile.Read(ref _leases) == 0;

        internal ReceiptPeer(ReceiptPeers owner, IContainer services, BlockHeader initial, int identity, int version)
        {
            _serializer = services.Resolve<IMessageSerializationService>();
            using PrivateKey key = new(((UInt256)identity).ToBigEndian());
            _session.Node.Returns(new Node(key.PublicKey, "127.0.0.1", 30303));
            _version = version;
            _handler = CreateProtocolHandler(services, _session, "eth", version);
            _session.When(session => session.DeliverMessage(Arg.Any<P2PMessage>())).Do(call =>
            {
                using P2PMessage message = call.Arg<P2PMessage>();
                switch (message)
                {
                    case GetReceiptsMessage70 receipts:
                        ReceiptRequest request = new(this, receipts.RequestId, receipts.Hashes.AsSpan().ToArray(), receipts.FirstBlockReceiptIndex,
                            receipts.MaxReceiptsPerBlock.ToArray());
                        _pending.TryAdd(request.Id, request);
                        Requests.Enqueue(request);
                        owner.Requests.Writer.TryWrite(request);
                        Respond?.Invoke(request);
                        break;
                    case Eth66Messages.GetReceiptsMessage wrappedReceipts:
                        ReceiptRequest wrapped = new(this, wrappedReceipts.RequestId, wrappedReceipts.EthMessage.Hashes.AsSpan().ToArray(), 0,
                            wrappedReceipts.EthMessage.MaxReceiptsPerBlock.ToArray());
                        _pending.TryAdd(wrapped.Id, wrapped);
                        Requests.Enqueue(wrapped);
                        owner.Requests.Writer.TryWrite(wrapped);
                        Respond?.Invoke(wrapped);
                        break;
                    case Eth66Messages.GetBlockHeadersMessage headers:
                        BlockHeader header = headers.EthMessage.StartBlockHash is { } hash && owner.Blocks.TryGetValue(hash, out (BlockHeader Header, TxReceipt[] Receipts) block)
                            ? block.Header : initial;
                        using (Eth66Messages.BlockHeadersMessage reply = new(headers.RequestId,
                            new Eth62Messages.BlockHeadersMessage(new ArrayPoolList<BlockHeader>(1) { header }))) Deliver(reply);
                        break;
                    case Eth66Messages.GetBlockBodiesMessage bodies:
                        Interlocked.Increment(ref _bodyRequests);
                        using (Eth66Messages.BlockBodiesMessage reply = new(bodies.RequestId, new Eth62Messages.BlockBodiesMessage(Array.Empty<BlockBody>()))) Deliver(reply);
                        break;
                }
            });
            _handler.Init(Substitute.For<IProtocolRegistrar>());
            if (version >= 69)
            {
                using StatusMessage69 status = new()
                {
                    ProtocolVersion = (byte)version,
                    NetworkId = owner.Server.NetworkId,
                    GenesisHash = owner.Server.Genesis.Hash!,
                    LatestBlock = initial.Number,
                    LatestBlockHash = initial.Hash!,
                    ForkId = services.Resolve<IForkInfo>().GetForkId(initial.Number, initial.Timestamp),
                };
                Deliver(status);
            }
            else
            {
                using Eth62Messages.StatusMessage status = new()
                {
                    ProtocolVersion = (byte)version,
                    NetworkId = owner.Server.NetworkId,
                    GenesisHash = owner.Server.Genesis.Hash!,
                    BestHash = initial.Hash!,
                    TotalDifficulty = 1,
                    ForkId = services.Resolve<IForkInfo>().GetForkId(initial.Number, initial.Timestamp),
                };
                Deliver(status);
            }
            SyncPeer.IsInitialized = true;
        }

        internal void Reply(ReceiptRequest request, TxReceipt[] receipts, bool partial)
        {
            if (!_pending.TryRemove(request.Id, out _)) throw new InvalidOperationException("ETH fixture request is no longer pending.");
            SendReply(request, receipts, partial);
        }

        internal void Reply(ReceiptRequest request, TxReceipt[][] receipts, bool partial)
        {
            if (!_pending.TryRemove(request.Id, out _)) throw new InvalidOperationException("ETH fixture request is no longer pending.");
            SendReply(request, receipts, partial);
        }

        private void SendReply(ReceiptRequest request, TxReceipt[] receipts, bool partial) =>
            SendReply(request, receipts.Length == 0 ? Array.Empty<TxReceipt[]>() : [receipts], partial);

        private void SendReply(ReceiptRequest request, TxReceipt[][] receipts, bool partial)
        {
            ArrayPoolList<TxReceipt[]?> blocks = new(receipts.Length);
            blocks.AddRange(receipts);
            if (_version >= 70)
            {
                using ReceiptsMessage70 reply = new(request.Id, blocks, partial);
                Deliver(reply);
            }
            else if (_version >= 69)
            {
                using ReceiptsMessage69 reply = new(request.Id, new ReceiptsInnerMessage69(blocks));
                Deliver(reply);
            }
            else
            {
                using Eth66Messages.ReceiptsMessage reply = new(request.Id, new Eth63Messages.ReceiptsMessage(blocks));
                Deliver(reply);
            }
        }

        internal void CompletePending()
        {
            foreach (KeyValuePair<long, ReceiptRequest> pending in _pending)
                if (_pending.TryRemove(pending.Key, out ReceiptRequest request)) SendReply(request, Array.Empty<TxReceipt>(), false);
        }

        private void Deliver(P2PMessage message)
        {
            byte[] content = message switch
            {
                StatusMessage69 value => SerializeMessage(_serializer, value),
                Eth62Messages.StatusMessage value => SerializeMessage(_serializer, value),
                ReceiptsMessage70 value => SerializeMessage(_serializer, value),
                ReceiptsMessage69 value => SerializeMessage(_serializer, value),
                Eth66Messages.ReceiptsMessage value => SerializeMessage(_serializer, value),
                Eth66Messages.BlockHeadersMessage value => SerializeMessage(_serializer, value),
                Eth66Messages.BlockBodiesMessage value => SerializeMessage(_serializer, value),
                _ => throw new ArgumentException("Unexpected ETH test message.", nameof(message)),
            };
            _handler.HandleMessage(new LeaseCountingPacket(this, content) { PacketType = (byte)message.PacketType });
        }

        public void Dispose() => _handler.Dispose();

        /// <summary>A received packet that counts the content leases its handler has not released yet.</summary>
        private sealed class LeaseCountingPacket(ReceiptPeer peer, byte[] content) : ZeroPacket
        {
            public override ReadOnlySpan<byte> Content => content;

            public override IMemoryOwner<byte> LeaseContent()
            {
                Interlocked.Increment(ref peer._leases);
                return new Lease(peer, content);
            }

            private sealed class Lease(ReceiptPeer peer, byte[] content) : IMemoryOwner<byte>
            {
                private ReceiptPeer? _peer = peer;

                public Memory<byte> Memory => content;

                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _peer, null) is { } owner) Interlocked.Decrement(ref owner._leases);
                }
            }
        }
    }

    private static byte[] SerializeMessage<T>(IMessageSerializationService serializer, T message) where T : P2PMessage
    {
        using ArrayPoolSpan<byte> encoded = serializer.Serialize(message);
        return encoded.AsReadOnlyMemory().ToArray();
    }

    private static IProtocolHandler CreateProtocolHandler(IContainer services, ISession session, string protocol, int version)
    {
        // A substitute does not run the interface's default member, and the tracker's constructor is not visible here.
        session.InboundReceipts.Returns((PacketReceiptTracker)Activator.CreateInstance(typeof(PacketReceiptTracker), nonPublic: true)!);
        IProtocolHandler? created = null;
        foreach (IProtocolHandlerFactory factory in services.Resolve<IProtocolHandlerFactory[]>())
            if (factory.ProtocolCode == protocol && factory.TryCreate(session, version, out created)) break;
        Assert.That(created, Is.AssignableTo<IProtocolHandler>());
        return (IProtocolHandler)created!;
    }

    private sealed class SnapSession : IDisposable
    {
        private readonly ISession _session = Substitute.For<ISession>();
        private readonly IMessageSerializationService _serializer;
        private readonly IProtocolHandler _handler;
        private readonly TaskCompletionSource<(int Type, byte[] Rlp)> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal SnapSession(IContainer services, int version)
        {
            _serializer = services.Resolve<IMessageSerializationService>();
            using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
            _session.Node.Returns(new Node(key.PublicKey, "127.0.0.1", 30303));
            _session.When(session => session.InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>()))
                .Do(call => _response.TrySetException(new InvalidOperationException($"Unexpected disconnect: {call[0]} {call[1]}")));
            _handler = CreateProtocolHandler(services, _session, Protocol.Snap, version);
            _session.When(session => session.DeliverMessage(Arg.Any<P2PMessage>())).Do(call =>
            {
                using P2PMessage message = call.Arg<P2PMessage>();
                if (message is GetByteCodesMessage outgoing)
                {
                    using ByteCodesMessage reply = new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { new byte[] { 0x60, 0x00 } }))
                    {
                        RequestId = outgoing.RequestId,
                    };
                    Deliver(reply);
                }
                else
                {
                    _response.TrySetResult((message.PacketType, Serialize(message)));
                }
            });
        }

        internal async Task AssertUnavailableThenQueryAsync(P2PMessage request, byte[] expected)
        {
            Deliver(request);
            (int type, byte[] rlp) = await _response.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(type, Is.EqualTo(request.PacketType + 1));
                Assert.That(rlp, Is.EqualTo(expected));
            }
            using IByteArrayList code = await ((ISnapSyncPeer)_handler)
                .GetByteCodes([Keccak.Compute("requested code").ValueHash256], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(code.Count, Is.EqualTo(1));
            Assert.That(code[0].ToArray(), Is.EqualTo(new byte[] { 0x60, 0x00 }));
            _session.DidNotReceive().InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>());
        }

        private void Deliver(P2PMessage message) =>
            _handler.HandleMessage(new Packet(Serialize(message)) { PacketType = message.PacketType });

        public void Dispose() => _handler.Dispose();

        private byte[] Serialize(P2PMessage message) => message switch
        {
            GetAccountRangeMessage value => SerializeMessage(_serializer, value),
            AccountRangeMessage value => SerializeMessage(_serializer, value),
            GetStorageRangeMessage value => SerializeMessage(_serializer, value),
            StorageRangeMessage value => SerializeMessage(_serializer, value),
            GetByteCodesMessage value => SerializeMessage(_serializer, value),
            ByteCodesMessage value => SerializeMessage(_serializer, value),
            GetTrieNodesMessage value => SerializeMessage(_serializer, value),
            TrieNodesMessage value => SerializeMessage(_serializer, value),
            GetBlockAccessListsMessage value => SerializeMessage(_serializer, value),
            BlockAccessListsMessage value => SerializeMessage(_serializer, value),
            _ => throw new ArgumentException("Unexpected SNAP test message.", nameof(message)),
        };
    }

    [Test]
    public async Task Execution_data_directory_scopes_inherited_paths_and_preserves_memory_databases(
        [Values(null, "relative", "absolute")] string? directoryKind)
    {
        string directory = PeerTestDirectory();
        string? dataDirectory = directoryKind switch
        {
            "relative" => Path.GetRelativePath(Environment.CurrentDirectory, directory),
            "absolute" => directory,
            _ => null,
        };
        await using ExecutionPeerTransport transport = new("sepolia", Nethermind.Logging.LimboLogs.Instance,
            new VerifiedHead(0, 0, KnownHashes.SepoliaGenesis, Hash256.Zero), 0, dataDirectory);
        IContainer services = Services(transport);
        IInitConfig configuration = services.Resolve<IInitConfig>();
        string expected = Path.Combine(directory, "el", "sepolia");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.DataDir, Is.EqualTo(dataDirectory is null
                ? "src/Nethermind/artifacts/lightclient-execution" : expected));
            Assert.That(configuration.BaseDbPath, Is.EqualTo(dataDirectory is null ? "db" : Path.Combine(expected, "db")));
            Assert.That(services.Resolve<IKeyStoreConfig>().KeyStoreDirectory,
                Is.EqualTo(Path.GetFullPath(dataDirectory ?? "src/Nethermind/artifacts/lightclient-execution")));
            Assert.That(configuration.DiagnosticMode, Is.EqualTo(DiagnosticMode.MemDb));
            Assert.That(services.ResolveKeyed<IDb>(DbNames.Headers), Is.TypeOf<MemDb>());
        }
    }

    [Test]
    public async Task Execution_port_configures_both_tcp_and_discovery([Values(1, 30317, 65535)] int port)
    {
        await using ExecutionPeerTransport transport = new("sepolia", Nethermind.Logging.LimboLogs.Instance,
            new VerifiedHead(0, 0, KnownHashes.SepoliaGenesis, Hash256.Zero), 0, port: port);
        INetworkConfig configuration = Services(transport).Resolve<INetworkConfig>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.P2PPort, Is.EqualTo(port));
            Assert.That(configuration.DiscoveryPort, Is.EqualTo(port));
        }
    }

    [Test]
    public async Task Execution_startup_cancels_before_network_binding([Values] bool alreadyCanceled)
    {
        await using ExecutionPeerTransport transport = new("mainnet", Nethermind.Logging.LimboLogs.Instance,
            new VerifiedHead(0, 0, KnownHashes.MainnetGenesis, Hash256.Zero), 0);
        IPResolver resolver = (IPResolver)Services(transport).Resolve<IIPResolver>();
        TaskCompletionSource<IIPResolver.NethermindIp> resolution = new(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(IPResolver).GetField("_resolveTask", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(resolver, resolution.Task);
        using CancellationTokenSource stop = new();
        if (alreadyCanceled) stop.Cancel();
        Task start = transport.StartAsync(stop.Token);
        try
        {
            if (!alreadyCanceled) Assert.That(start.IsCompleted, Is.False);
            stop.Cancel();
            Assert.That(async () => await start.WaitAsync(TimeSpan.FromSeconds(5)), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(resolution.Task.IsCompleted, Is.False, "Cancellation must not wait for external IP resolution.");
        }
        finally
        {
            resolution.TrySetException(new IOException("Test IP resolution stopped."));
            _ = resolution.Task.Exception;
            try { await start; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    [Test]
    public async Task Production_discovery_storage_restarts_and_revalidates_signed_enrs([Values] bool tamper)
    {
        string directory = PeerTestDirectory();
        try
        {
            using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
            NodeRecord record = new();
            record.SetEntry(new SecP256k1Entry(key.CompressedPublicKey));
            record.SetEntry(new IpEntry(IPAddress.Parse("8.8.8.8")));
            record.SetEntry(new TcpEntry(30303));
            record.SetEntry(new UdpEntry(30303));
            new NodeRecordSigner(new Ecdsa(), key).Sign(record);
            NetworkNode node = new(record.ToString());
            await using (ExecutionPeerTransport first = new("mainnet", Nethermind.Logging.LimboLogs.Instance,
                new VerifiedHead(0, 0, KnownHashes.MainnetGenesis, Hash256.Zero), 0, directory))
            {
                INetworkStorage storage = Services(first).ResolveKeyed<INetworkStorage>(DbNames.DiscoveryV5Nodes);
                storage.StartBatch();
                storage.UpdateNodes([node]);
                storage.Commit();
            }
            if (tamper)
            {
                node.Enr!.Signature = new Signature(new byte[64], 0);
                string persisted = Convert.ToHexString(key.PublicKey.Bytes) + ","
                    + Convert.ToHexString(NetworkNodeDecoder.Instance.Encode(node)) + Environment.NewLine;
                await File.WriteAllTextAsync(Path.Combine(directory, "el/mainnet/discovery", SimpleFilePublicKeyDb.DbFileName), persisted);
            }
            await using ExecutionPeerTransport resumed = new("mainnet", Nethermind.Logging.LimboLogs.Instance,
                new VerifiedHead(0, 0, KnownHashes.MainnetGenesis, Hash256.Zero), 0, directory);
            NetworkNode[] restored = Services(resumed).ResolveKeyed<INetworkStorage>(DbNames.DiscoveryV5Nodes).GetPersistedNodes();
            if (tamper) Assert.That(restored, Is.Empty);
            else
            {
                NetworkNode restoredNode = restored.Single();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(restoredNode.NodeId, Is.EqualTo(key.PublicKey));
                    Assert.That(restoredNode.IsEnr, Is.True);
                }
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    [Test]
    public async Task Oversized_discovery_cache_is_preserved_and_does_not_block_startup()
    {
        string directory = PeerTestDirectory();
        string cacheDirectory = Path.Combine(directory, "el/mainnet/discovery");
        Directory.CreateDirectory(cacheDirectory);
        string path = Path.Combine(cacheDirectory, SimpleFilePublicKeyDb.DbFileName);
        try
        {
            await File.WriteAllBytesAsync(path, new byte[2 * 1024 * 1024 + 1]);
            await using ExecutionPeerTransport transport = new("mainnet", Nethermind.Logging.LimboLogs.Instance,
                new VerifiedHead(0, 0, KnownHashes.MainnetGenesis, Hash256.Zero), 0, directory);
            INetworkStorage storage = Services(transport).ResolveKeyed<INetworkStorage>(DbNames.DiscoveryV5Nodes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.GetPersistedNodes(), Is.Empty);
                Assert.That(File.Exists(path), Is.False);
                Assert.That(Directory.GetFiles(cacheDirectory, "*.invalid-*"), Has.Length.EqualTo(1));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static IContainer Services(ExecutionPeerTransport transport) => (IContainer)typeof(ExecutionPeerTransport)
        .GetField("_services", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;

    private static string PeerTestDirectory() => Path.Combine(TestContext.CurrentContext.WorkDirectory, "artifacts",
        "NethermindLightClientPeerTests", Guid.NewGuid().ToString("N"));

    [Test]
    public void Discovery_snapshot_retains_only_a_bounded_set_of_signed_records()
    {
        using MemDb db = new();
        NetworkStorage storage = new(db, Nethermind.Logging.LimboLogs.Instance);
        BoundedEnrStorage bounded = new(storage);
        NetworkNode[] nodes = new NetworkNode[BoundedEnrStorage.Capacity + 1];
        for (int i = 0; i < nodes.Length; i++)
        {
            using PrivateKey key = new(((UInt256)(i + 1)).ToBigEndian());
            NodeRecord record = new();
            record.SetEntry(new SecP256k1Entry(key.CompressedPublicKey));
            new NodeRecordSigner(new Ecdsa(), key).Sign(record);
            nodes[i] = new(record.ToString());
        }
        bounded.StartBatch();
        bounded.UpdateNodes(nodes);
        bounded.Commit();
        Assert.That(bounded.GetPersistedNodes(), Has.Length.EqualTo(BoundedEnrStorage.Capacity));
        bounded.StartBatch();
        bounded.UpdateNodes([nodes[^1]]);
        bounded.Commit();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounded.GetPersistedNodes().Single().NodeId, Is.EqualTo(nodes[^1].NodeId));
            Assert.That(new NetworkStorage(db, Nethermind.Logging.LimboLogs.Instance).GetPersistedNodes().Single().NodeId, Is.EqualTo(nodes[^1].NodeId));
        }
    }

    [Test]
    public async Task Relay_pool_interface_serves_verified_blob_sidecars_and_cells(
        [Values(ProofVersion.V0, ProofVersion.V1)] ProofVersion version, [Values] bool recycleSource)
    {
        await KzgPolynomialCommitments.InitializeAsync(Nethermind.Logging.LimboLogs.Instance.GetClassLogger<TransportTests>());
        IBlobProofsManager proofs = IBlobProofsManager.For(version);
        byte[] secondBlob = new byte[131_072];
        secondBlob[31] = 1;
        ShardBlobNetworkWrapper wrapper = proofs.AllocateWrapper(new byte[131_072], secondBlob);
        proofs.ComputeProofsAndCommitments(wrapper);
        Transaction transaction = new()
        {
            Type = TxType.Blob,
            ChainId = 1,
            Nonce = 7,
            GasLimit = 21_000,
            DecodedMaxFeePerGas = 10,
            GasPrice = 2,
            MaxFeePerBlobGas = 2,
            To = Address.Zero,
            BlobVersionedHashes = proofs.ComputeHashes(wrapper),
        };
        using PrivateKey key = new("0x0000000000000000000000000000000000000000000000000000000000000001");
        new EthereumEcdsa(1).Sign(key, transaction);
        transaction.Hash = transaction.CalculateHash();
        using BoundedTransactionRelay relay = new();
        MempoolTransaction mempoolTransaction = new(transaction, wrapper);
        MempoolTransaction source = recycleSource
            ? MempoolTxDecoder.Instance.DecodeCompleteNotNull(MempoolTxDecoder.Instance.Encode(mempoolTransaction), RlpBehaviors.PoolBlobBuffers)
            : mempoolTransaction;
        ShardBlobNetworkWrapper sourceWrapper = source.NetworkWrapper!;
        relay.AddVerified(source);
        if (recycleSource) new Transaction.PoolPolicy().Return(source.Transaction);
        ITxPool pool = relay;
        bool foundTransaction = pool.TryGetPendingTransaction(transaction.Hash, out MempoolTransaction? served);
        bool foundMetadata = pool.TryGetPendingTransactionWithoutBlobs(transaction.Hash, out MempoolTransaction? metadata);
        Assert.That((foundTransaction, foundMetadata), Is.EqualTo((true, true)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.SupportsBlobs, Is.True);
            Assert.That(pool.IsKnown(transaction.Hash), Is.True);
            Assert.That(served!.Hash, Is.EqualTo(transaction.Hash));
            Assert.That(Rlp.Encode(served.Transaction), Is.EqualTo(Rlp.Encode(transaction)));
            Assert.That(served.NetworkWrapper, Is.SameAs(sourceWrapper));
            Assert.That(metadata!.NetworkWrapper!.Blobs, Is.Empty);
            Assert.That(pool.GetPendingBlobTransactionsCount(), Is.EqualTo(1));
            Assert.That(pool.GetPendingTransactionsCount(), Is.Zero);
        }
        if (version == ProofVersion.V1)
        {
            byte[] hash = transaction.BlobVersionedHashes[1]!;
            bool foundBlob = relay.TryGetBlobAndProofV1(hash, out byte[]? blob, out ReadOnlyMemory<byte> flatProofs);
            bool foundCells = pool.TryGetBlobCellsAndProofsV1(hash, BlobCellMask.FromIndices([0, 127]),
                out BlobCellMask mask, out byte[][]? cells, out byte[][]? selectedProofs);
            ShardBlobNetworkWrapper partial = new([], [wrapper.Commitments[1]], wrapper.GetProofs(128, 128).ToArray(), version, mask, cells);
            byte[]?[] blobs = new byte[3][];
            ReadOnlyMemory<byte>[] batchProofs = new ReadOnlyMemory<byte>[3];
            int found = pool.TryGetBlobsAndProofsV1([hash, Keccak.Compute("unavailable blob").BytesToArray(), transaction.BlobVersionedHashes[0]!], blobs, batchProofs);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(foundBlob, Is.True);
                Assert.That(foundCells, Is.True);
                Assert.That(blob, Is.SameAs(sourceWrapper.Blobs[1]));
                Assert.That(flatProofs.ToArray(), Is.EqualTo(wrapper.GetProofs(128, 128).ToArray()));
                Assert.That(found, Is.EqualTo(2));
                Assert.That(blobs[0], Is.SameAs(sourceWrapper.Blobs[1]));
                Assert.That(blobs[1], Is.Null);
                Assert.That(blobs[2], Is.SameAs(sourceWrapper.Blobs[0]));
                Assert.That(batchProofs[0].ToArray(), Is.EqualTo(wrapper.GetProofs(128, 128).ToArray()));
                Assert.That(batchProofs[1].IsEmpty, Is.True);
                Assert.That(batchProofs[2].ToArray(), Is.EqualTo(wrapper.GetProofs(0, 128).ToArray()));
                Assert.That(BlobCellsHelper.ValidateCells(partial), Is.True);
                Assert.That(selectedProofs, Is.EqualTo(new[] { wrapper.GetProofs(128).ToArray(), wrapper.GetProofs(255).ToArray() }));
                Assert.That(pool.TryGetBlobAndProofV0(hash, out _, out _), Is.False);
            }
        }
        else
        {
            Assert.That(pool.TryGetBlobAndProofV0(transaction.BlobVersionedHashes[1]!, out byte[]? blob, out byte[]? proof), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(blob, Is.SameAs(sourceWrapper.Blobs[1]));
                Assert.That(proof, Is.EqualTo(wrapper.GetProofs(1).ToArray()));
                Assert.That(relay.TryGetBlobAndProofV1(transaction.BlobVersionedHashes[1]!, out _, out _), Is.False);
            }
        }
        bool removed = pool.RemoveTransaction(transaction.Hash);
        bool retainedAfterRemoval = pool.TryGetPendingTransaction(transaction.Hash, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed, Is.True);
            Assert.That(retainedAfterRemoval, Is.False);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Rebroadcast_of_a_shared_hash_announces_the_retained_variant(CancellationToken token)
    {
        await using ExecutionPeers peers = new(1);
        BoundedTransactionRelay relay = (BoundedTransactionRelay)Services(peers.Transport).Resolve<ITxPool>();
        Transaction first = EvmExecutorTests.CreateProvedFrameSubmission(1);
        Transaction second = EvmExecutorTests.CreateProvedFrameSubmission(2);

        await peers.Transport.BroadcastTransactionAsync(new MempoolTransaction(first, null) { PayerAddress = EvmExecutorTests.Contract }, token);
        await peers.Transport.BroadcastTransactionAsync(new MempoolTransaction(second, null) { PayerAddress = EvmExecutorTests.Contract }, token);
        Transaction[] announced = peers.Ordered[0].SyncPeer.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ISyncPeer.SendNewTransaction))
            .Select(call => (Transaction)call.GetArguments()[0]!)
            .ToArray();
        Hash256 announcedFullHash = FrameTxHash.ComputeFullHash(announced[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Hash, Is.EqualTo(first.Hash));
            Assert.That(announced, Has.Length.EqualTo(2));
            Assert.That(announcedFullHash, Is.EqualTo(FrameTxHash.ComputeFullHash(first)));
            Assert.That(relay.TryGetPendingTransactionByFullHash(announcedFullHash.ValueHash256, out _), Is.True);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task A_full_relay_returns_the_rpc_limit_error(CancellationToken token)
    {
        await using ExecutionPeerTransport transport = new("sepolia", Nethermind.Logging.LimboLogs.Instance,
            new VerifiedHead(0, 0, KnownHashes.SepoliaGenesis, Keccak.Zero));
        BoundedTransactionRelay relay = (BoundedTransactionRelay)Services(transport).Resolve<ITxPool>();
        byte[] data = new byte[32 * 1024];
        Transaction transaction = new()
        {
            Hash = Keccak.Compute("last submission"),
            Data = data,
        };
        int fits = (32 * 1024 * 1024) / (transaction.GetLength() * 2 + 1024);
        for (int i = 0; i < fits; i++)
            relay.AddVerified(new Transaction { Hash = Keccak.Compute(i.ToString()), Data = data });

        Assert.That(async () => await transport.BroadcastTransactionAsync(transaction, token),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32005));
        Assert.That(relay.IsKnown(transaction.Hash!), Is.False);
    }

    [Test]
    public async Task Peer_serving_scheduler_bounds_queue_and_cleans_up_shutdown()
    {
        LightPeerRequestScheduler scheduler = new(Nethermind.Logging.LimboLogs.Instance);
        TaskCompletionSource occupied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        int cleaned = 0;
        Task Run(ServingRequest _, CancellationToken token)
        {
            if (Interlocked.Increment(ref active) == 2) occupied.TrySetResult();
            return release.Task.WaitAsync(token);
        }
        Assert.That(scheduler.TryScheduleTask(new ServingRequest(), Run, TimeSpan.FromHours(1)), Is.True);
        Assert.That(scheduler.TryScheduleTask(new ServingRequest(), Run, TimeSpan.FromHours(1)), Is.True);
        await occupied.Task;
        for (int i = 0; i < 32; i++)
            Assert.That(scheduler.TryScheduleTask(new ServingRequest(), (_, token) =>
            {
                Assert.That(token.IsCancellationRequested, Is.True);
                Interlocked.Increment(ref cleaned);
                return Task.CompletedTask;
            }), Is.True);
        Assert.That(scheduler.TryScheduleTask(new ServingRequest(), Run), Is.False);
        await scheduler.DisposeAsync();
        bool scheduledAfterDisposal = scheduler.TryScheduleTask(new ServingRequest(), Run);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleaned, Is.EqualTo(32));
            Assert.That(scheduledAfterDisposal, Is.False);
        }
    }

    private sealed record ServingRequest : IBackgroundTaskRequest<ServingRequest>;

    [Test]
    [CancelAfter(30_000)]
    public async Task BAL_requests_follow_the_target_fork_when_started_before_activation(
        [Values(-1, 0, 1)] int offset, CancellationToken token)
    {
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), Nethermind.Logging.LimboLogs.Instance)
            .LoadEmbeddedOrFromFile("sepolia.json");
        ulong activation = chainSpec.Parameters.Eip7928TransitionTimestamp!.Value;
        await using ExecutionPeers peers = new(1, startupTimestamp: activation - 1);
        BlockHeader header = peers.Header;
        header.Timestamp = (ulong)((long)activation + offset);
        header.Hash = header.CalculateHash();

        Assert.That(Services(peers.Transport).Resolve<IProtocolsManager>().GetHighestProtocolVersion(Protocol.Snap), Is.EqualTo(2));
        if (offset < 0)
            Assert.That(async () => await peers.Transport.GetBlockAccessListAsync(header, token), Throws.TypeOf<NotSupportedException>());
        else
            Assert.That((await peers.Transport.GetBlockAccessListAsync(header, token)).WireHash, Is.EqualTo(header.BlockAccessListHash));
        Assert.That(peers.Counts(AllocationContexts.BlockAccessLists), Is.EqualTo(new[] { offset < 0 ? 0 : 1 }));
    }

    [Test]
    public async Task Execution_transport_uses_discv5_without_direct_bootnode_candidates()
    {
        await using ExecutionPeerTransport transport = new("mainnet", Nethermind.Logging.LimboLogs.Instance,
            new VerifiedHead(0, 0, KnownHashes.MainnetGenesis, Hash256.Zero), 0);
        IContainer services = Services(transport);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(services.Resolve<IDiscoveryConfig>().DiscoveryVersion, Is.EqualTo(DiscoveryVersion.V5));
            Assert.That(services.Resolve<INetworkConfig>().EnableExternalIpResolution, Is.True);
            Assert.That(services.Resolve<IIPResolver>(), Is.TypeOf<IPResolver>());
            Assert.That(services.Resolve<NodesLoaderOptions>().LoadBootnodesAsPeerCandidates, Is.False);
        }

        await foreach (Node node in services.Resolve<NodesLoader>().DiscoverNodes(default))
            Assert.That(node.IsBootnode, Is.False);
    }

    [Test]
    public async Task Execution_discovery_can_start_with_the_real_genesis_before_consensus_bootstrap(
        [Values("mainnet", "sepolia", "hoodi")] string network)
    {
        await using ExecutionPeerTransport transport = new(network, Nethermind.Logging.LimboLogs.Instance);
        IContainer services = Services(transport);
        ISyncServer server = services.Resolve<ISyncServer>();
        PreBlockCaches caches = services.Resolve<MainProcessingContext>().LifetimeScope.Resolve<PreBlockCaches>();
        Hash256 expected = network switch
        {
            "mainnet" => KnownHashes.MainnetGenesis,
            "sepolia" => KnownHashes.SepoliaGenesis,
            "hoodi" => KnownHashes.HoodiGenesis,
            _ => throw new ArgumentOutOfRangeException(nameof(network)),
        };

        Assert.That(server.Head, Is.SameAs(server.Genesis));
        using MemoryManager<byte>? genesisRlp = server.FindBlockRlp(expected);
        using IOwnedReadOnlyList<byte> genesisHeaderRlp = server.FindHeadersRlp(expected, 1, 0, false);
        Assert.That(genesisRlp, Is.Not.Null);
        Block? genesis = Rlp.Decode<Block>(genesisRlp!.Memory.Span);
        Assert.That(genesis, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Head!.Number, Is.Zero);
            Assert.That(server.Head.CalculateHash(), Is.EqualTo(expected));
            Assert.That(server.Genesis.Hash, Is.EqualTo(expected));
            Assert.That(Keccak.Compute(genesisHeaderRlp.AsSpan()), Is.EqualTo(expected));
            Assert.That(genesis!.Header.Hash, Is.EqualTo(expected));
            Assert.That(genesis.Header.CalculateHash(), Is.EqualTo(expected));
            Assert.That(genesis.Header.StateRoot, Is.EqualTo(server.Genesis.StateRoot));
            Assert.That(server.GetTotalDifficulty(server.Head), Is.EqualTo(server.Genesis.Difficulty));
            Assert.That(server.Head.Timestamp, Is.EqualTo(server.Genesis.Timestamp));
            Assert.That(server.Head.StateRoot, Is.EqualTo(server.Genesis.StateRoot));
            Assert.That(Capacity(caches.StateCache), Is.EqualTo(4));
            Assert.That(Capacity(caches.StorageCache), Is.EqualTo(4));
        }

        static int Capacity<TKey, TValue>(SeqlockCache<TKey, TValue> cache) where TKey : struct, IHash64bit<TKey> =>
            ((Array)typeof(SeqlockCache<TKey, TValue>).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(cache)!).Length;
    }

    [Test]
    public async Task Unresolved_Gloas_heads_preserve_the_last_known_execution_status([Values] bool updateHead)
    {
        ulong timestamp = BeaconChainSpec.Sepolia.GenesisTime + 11_311_456 * BeaconChainSpec.Sepolia.SecondsPerSlot;
        VerifiedHead unresolved = new(11_311_456, 0, Keccak.Compute("authenticated execution header"), Hash256.Zero);
        await using ExecutionPeerTransport transport = new("sepolia", Nethermind.Logging.LimboLogs.Instance,
            updateHead ? null : unresolved, timestamp);
        ISyncServer server = Services(transport).Resolve<ISyncServer>();
        IForkInfo forks = Services(transport).Resolve<IForkInfo>();
        if (updateHead) transport.UpdateHead(unresolved, timestamp);

        Assert.That(server.Head, Is.SameAs(server.Genesis));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Head!.Number, Is.Zero);
            Assert.That(server.Head.Hash, Is.EqualTo(KnownHashes.SepoliaGenesis));
            Assert.That(server.Head.CalculateHash(), Is.EqualTo(KnownHashes.SepoliaGenesis));
            Assert.That(server.Head.Timestamp, Is.EqualTo(0x6159af19UL));
            Assert.That(forks.GetForkId(server.Head.Number, server.Head.Timestamp), Is.EqualTo(new Nethermind.Network.ForkId(0xfe3366e7, 1_735_371)));
        }
        VerifiedHead resolved = unresolved with { Number = 12_345_678, StateRoot = Keccak.Compute("verified state root") };

        transport.UpdateHead(resolved, timestamp);

        BlockHeader published = server.Head!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(published.Number, Is.EqualTo(resolved.Number));
            Assert.That(published.Hash, Is.EqualTo(resolved.BlockHash));
            Assert.That(published.StateRoot, Is.EqualTo(resolved.StateRoot));
            Assert.That(published.Timestamp, Is.EqualTo(timestamp));
            Assert.That(forks.GetForkId(published.Number, published.Timestamp), Is.EqualTo(new Nethermind.Network.ForkId(0x6c1d9423, 0)));
        }

        transport.UpdateHead(unresolved with { Slot = unresolved.Slot + 1, BlockHash = Keccak.Compute("next unresolved head") }, timestamp + 12);

        Assert.That(server.Head, Is.SameAs(published));
    }

    [Test]
    public void Verified_body_rejects_missing_transactions_or_withdrawals([Values] bool wrongTransactions)
    {
        BlockBody body = new([], [], []);
        BlockHeader header = EmptyHeader();
        if (wrongTransactions) header.TxRoot = Keccak.Compute("unavailable transaction");
        else header.WithdrawalsRoot = Keccak.Compute("unavailable withdrawal");

        Assert.Throws<InvalidDataException>(() => ExecutionPeerTransport.VerifyBlockBody(header, body));
    }

    [Test]
    public void Verified_receipts_reject_inconsistent_root([Values] bool wrongRoot)
    {
        BlockHeader header = EmptyHeader();
        if (wrongRoot) header.ReceiptsRoot = Keccak.Compute("unavailable receipt");

        if (wrongRoot)
            Assert.Throws<InvalidDataException>(() => ExecutionPeerTransport.VerifyReceipts(header, [], MainnetSpecProvider.Instance));
        else
            Assert.DoesNotThrow(() => ExecutionPeerTransport.VerifyReceipts(header, [], MainnetSpecProvider.Instance));
    }

    [Test]
    public void Block_body_uncles_are_bound_to_the_authenticated_header([Values] bool tamper)
    {
        BlockHeader header = EmptyHeader();
        BlockHeader uncle = EmptyHeader();
        uncle.Hash = uncle.CalculateHash();
        BlockBody body = new([], [uncle], []);
        header.UnclesHash = UnclesHash.Calculate(body.Uncles);
        if (tamper) body.Uncles[0] = EmptyHeader();
        if (tamper) body.Uncles[0].ExtraData = [0xff];

        if (tamper) Assert.That(() => ExecutionPeerTransport.VerifyBlockBody(header, body), Throws.TypeOf<InvalidDataException>());
        else Assert.That(() => ExecutionPeerTransport.VerifyBlockBody(header, body), Throws.Nothing);
    }

    [Test]
    public void Receipt_post_state_is_bound_to_its_fork([Values(4_369_999UL, 4_370_000UL)] ulong number, [Values] bool forged)
    {
        BlockHeader header = EmptyHeader();
        header.Number = number;
        IReleaseSpec spec = MainnetSpecProvider.Instance.GetSpec(header);
        TxReceipt receipt = new()
        {
            StatusCode = 0,
            PostTransactionState = spec.IsEip658Enabled ? null : Keccak.Compute("authenticated post state"),
            GasUsedTotal = 21_000,
            Logs = [],
            Bloom = Bloom.Empty,
        };
        header.ReceiptsRoot = ReceiptTrie.CalculateRoot(spec, [receipt], new ReceiptMessageDecoder());
        if (forged) receipt.PostTransactionState = Keccak.Compute("unauthenticated post state");
        if (forged)
            Assert.That(() => ExecutionPeerTransport.VerifyReceipts(header, [receipt], MainnetSpecProvider.Instance),
                Throws.TypeOf<InvalidDataException>());
        else Assert.That(() => ExecutionPeerTransport.VerifyReceipts(header, [receipt], MainnetSpecProvider.Instance), Throws.Nothing);
    }

    [Test]
    public void Receipt_bloom_is_derived_from_authenticated_logs_when_omitted_from_the_trie([Values] bool tamper)
    {
        TestSpecProvider provider = new(new ReleaseSpec { IsEip658Enabled = true, IsEip7668Enabled = true });
        BlockHeader header = EmptyHeader();
        LogEntry[] logs = [new(Address.Zero, [1, 2, 3], [Keccak.Compute("topic")])];
        TxReceipt receipt = new() { StatusCode = 0, GasUsedTotal = 21_000, Logs = logs, Bloom = tamper ? Bloom.Empty : new Bloom(logs) };
        header.ReceiptsRoot = ReceiptTrie.CalculateRoot(provider.GetSpec(header), [receipt], new ReceiptMessageDecoder());

        ExecutionPeerTransport.VerifyReceipts(header, [receipt], provider);

        Assert.That(receipt.Bloom, Is.EqualTo(new Bloom(logs)));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Failed_receipt_status_cannot_be_replaced_or_cached_as_a_post_state_root(CancellationToken token)
    {
        await using ExecutionPeers peers = new(2);
        peers.Receipts[0].StatusCode = 0;
        peers.Header.ReceiptsRoot = ReceiptTrie.CalculateRoot(peers.Transport.SpecProvider.GetSpec(peers.Header), peers.Receipts, new ReceiptMessageDecoder());
        peers.Header.Hash = peers.Header.CalculateHash();
        peers.Ordered[0].ReceiptTransform = receipts => [new(receipts[0]) { PostTransactionState = Keccak.Compute("forged root") }];

        TxReceipt[] first = await peers.Transport.GetReceiptsAsync(peers.Header, token);
        TxReceipt[] cached = await peers.Transport.GetReceiptsAsync(peers.Header, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first[0].StatusCode, Is.Zero);
            Assert.That(first[0].PostTransactionState, Is.Null);
            Assert.That(cached[0].StatusCode, Is.Zero);
            Assert.That(cached[0].PostTransactionState, Is.Null);
            Assert.That(peers.Counts(AllocationContexts.Receipts), Is.EqualTo(new[] { 1, 1 }));
        }
        peers.Ordered[0].SyncPeer.Received().Disconnect(DisconnectReason.BreachOfProtocol, Arg.Any<string>());
    }

    private static BlockHeader EmptyHeader() => new(Keccak.Zero, UnclesHash.Calculate([]), Address.Zero,
        UInt256.Zero, 10, 30_000_000, 1_700_000_000, [])
    {
        TxRoot = Keccak.EmptyTreeHash,
        ReceiptsRoot = Keccak.EmptyTreeHash,
        WithdrawalsRoot = WithdrawalTrie.CalculateRoot([]),
    };

    [TestCase("{", -32700)]
    [TestCase("[]", -32600)]
    [TestCase("42", -32600)]
    [TestCase("{\"jsonrpc\":2,\"method\":\"eth_chainId\",\"id\":1}", -32600)]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":true}", -32600)]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"eth_sendRawTransaction\",\"id\":1}", -32602)]
    public async Task Rpc_endpoint_rejects_invalid_requests(string request, int code)
    {
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(request));
        using MemoryStream responseBody = new();
        await InvokeAsync(requestBody, responseBody);
        using JsonDocument response = JsonDocument.Parse(responseBody.ToArray());
        Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(code));
    }

    [Test]
    public async Task Rpc_batch_preserves_ids_and_suppresses_notifications()
    {
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes("[{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":\"first\"},{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\"},{\"jsonrpc\":\"2.0\",\"method\":\"unknown\",\"id\":null}]"));
        using MemoryStream responseBody = new();
        await InvokeAsync(requestBody, responseBody);
        using JsonDocument response = JsonDocument.Parse(responseBody.ToArray());
        Assert.That(response.RootElement.GetArrayLength(), Is.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RootElement[0].GetProperty("id").GetString(), Is.EqualTo("first"));
            Assert.That(response.RootElement[0].GetProperty("result").GetString(), Is.EqualTo("0x1"));
            Assert.That(response.RootElement[1].GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(response.RootElement[1].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32601));
        }
    }

    [Test]
    public async Task Batch_byte_budget_preserves_successes_and_does_not_execute_remaining_items([Values] bool overBoundary)
    {
        int firstTokenBytes = BoundedJson.ResultLimit;
        int envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, result = "" }).Length - 2;
        int finalErrorBytes = JsonSerializer.SerializeToUtf8Bytes(RpcTestDriver.Error(null, -32005,
            "HTTP batch exceeds the 16 MiB response budget; submit remaining requests separately.")).Length;
        int secondTokenBytes = RpcTestDriver.BatchResponseLimit - finalErrorBytes - 4
            - firstTokenBytes - 2 * envelopeBytes + (overBoundary ? 1 : 0);
        using JsonDocument first = JsonDocument.Parse("\"" + new string('a', firstTokenBytes - 2) + "\"");
        using JsonDocument second = JsonDocument.Parse("\"" + new string('b', secondTokenBytes - 2) + "\"");
        using JsonDocument requests = JsonDocument.Parse("""
            [{"jsonrpc":"2.0","method":"first","id":1},
             {"jsonrpc":"2.0","method":"second","id":2},
             {"jsonrpc":"2.0","method":"later","id":"retained"},
             {"jsonrpc":"2.0","method":"notification"},
             {"jsonrpc":"2.0","method":"invalid","id":true}]
            """);
        int executions = 0;
        RecordingLogger logger = new();
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Response.Body = responseBody;
        await RpcTestDriver.WriteBatchAsync(context, requests.RootElement, (_, _, _) =>
            Task.FromResult<object>(Interlocked.Increment(ref executions) == 1 ? first.RootElement : second.RootElement),
            logger, CancellationToken.None);
        context.Response.Body.Position = 0;
        using JsonDocument response = await JsonDocument.ParseAsync(context.Response.Body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executions, Is.EqualTo(2));
            Assert.That(context.Response.Body.Length, Is.LessThanOrEqualTo(RpcTestDriver.BatchResponseLimit));
            Assert.That(response.RootElement.GetArrayLength(), Is.EqualTo(overBoundary ? 4 : 3));
            Assert.That(response.RootElement[0].GetProperty("id").GetInt32(), Is.EqualTo(1));
            Assert.That(response.RootElement[1].GetProperty("id").GetInt32(), Is.EqualTo(2));
            Assert.That(response.RootElement[0].GetProperty("result").GetString()!.Length, Is.EqualTo(firstTokenBytes - 2));
            if (overBoundary) Assert.That(response.RootElement[1].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            else Assert.That(response.RootElement[1].GetProperty("result").GetString()!.Length, Is.EqualTo(secondTokenBytes - 2));
            Assert.That(response.RootElement[2].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32005));
            Assert.That(logger.Entries[1], Does.Contain(overBoundary ? "error -32005" : "-> ok"));
            if (overBoundary)
            {
                Assert.That(response.RootElement[2].GetProperty("id").GetString(), Is.EqualTo("retained"));
                Assert.That(response.RootElement[3].GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(response.RootElement[3].GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32600));
                Assert.That(logger.Entries, Has.Count.EqualTo(2));
            }
            else
            {
                Assert.That(response.RootElement[2].GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(context.Response.Body.Length, Is.EqualTo(RpcTestDriver.BatchResponseLimit));
                Assert.That(logger.Entries, Has.Count.EqualTo(2));
            }
        }
    }

    [Test]
    public async Task Rpc_notifications_produce_no_response()
    {
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\"}"));
        using MemoryStream responseBody = new();
        DefaultHttpContext context = await InvokeAsync(requestBody, responseBody);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Response.StatusCode, Is.EqualTo(204));
            Assert.That(context.Response.Body.Length, Is.Zero);
        }
    }

    [Test]
    public async Task Rpc_requests_log_method_result_and_duration()
    {
        RecordingLogger logger = new();
        foreach (string request in new[]
        {
            "{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":1}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"unknown\",\"id\":2}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\"}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"unknown\\n\\u001bmethod\",\"id\":3}",
        })
        {
            using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(request));
            using MemoryStream responseBody = new();
            await InvokeAsync(requestBody, responseBody, logger);
        }

        Assert.That(logger.Entries, Has.Count.EqualTo(4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Entries[0], Does.Match(@"RPC eth_chainId -> ok in \d+(\.\d+)? ms"));
            Assert.That(logger.Entries[1], Does.Contain("RPC unknown -> error -32601 in "));
            Assert.That(logger.Entries[2], Does.Contain("RPC eth_chainId -> notification in "));
            Assert.That(logger.Entries[3], Does.Contain("RPC unknown  method -> error -32601 in "));
        }
    }

    [Test]
    public async Task Only_single_transaction_submission_can_exceed_the_standard_body_limit([Values] bool transaction)
    {
        string body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = transaction ? "eth_sendRawTransaction" : "eth_chainId",
            @params = new[] { "0x01" },
            padding = new string('x', RpcTestDriver.StandardRequestBodySize),
        });
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(body));
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        await RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance);
        Assert.That(context.Response.StatusCode, Is.EqualTo(transaction ? 200 : StatusCodes.Status413PayloadTooLarge));
        if (transaction)
        {
            context.Response.Body.Position = 0;
            using JsonDocument response = await JsonDocument.ParseAsync(context.Response.Body);
            Assert.That(response.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32601));
        }
    }

    [Test]
    public async Task Rpc_body_above_the_size_limit_is_refused([Values] bool rejectedByServer)
    {
        using Stream requestBody = rejectedByServer
            ? new OversizedBody()
            : new MemoryStream(new byte[RpcTestDriver.MaxRequestBodySize + 1]);
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;
        RecordingLogger logger = new();

        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        await RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, logger);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status413PayloadTooLarge));
        Assert.That(logger.Entries, Has.Count.EqualTo(1));
        Assert.That(logger.Entries[0], Does.Contain("body too large"));
    }

    [Test]
    [NonParallelizable]
    public async Task Rpc_endpoint_rejects_requests_above_active_limit()
    {
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] active = new Task[64];
        BlockingBody[] bodies = new BlockingBody[active.Length];
        MemoryStream[] responses = new MemoryStream[active.Length];
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        try
        {
            for (int i = 0; i < active.Length; i++)
            {
                bodies[i] = new BlockingBody(release.Task);
                DefaultHttpContext context = new();
                context.Request.Body = bodies[i];
                context.Response.Body = responses[i] = new MemoryStream();
                active[i] = RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance);
            }

            for (int i = 0; i < bodies.Length; i++)
                await bodies[i].Entered.WaitAsync(TimeSpan.FromSeconds(10));

            using MemoryStream requestBody = new(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":1}"));
            using MemoryStream responseBody = new();
            DefaultHttpContext rejected = await InvokeAsync(requestBody, responseBody);
            Assert.That(rejected.Response.StatusCode, Is.EqualTo(StatusCodes.Status429TooManyRequests));
        }
        finally
        {
            release.TrySetResult(true);
            try { await Task.WhenAll(active.Where(static task => task is not null)); }
            finally
            {
                foreach (BlockingBody body in bodies) body?.Dispose();
                foreach (MemoryStream response in responses) response?.Dispose();
            }
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Rpc_batch_deadline_returns_gateway_timeout_and_accepts_next_request()
    {
        WaitingExecutionSource source = new();
        ManualDeadlineClock clock = new();
        using RpcBackend rpc = new(source, () => new VerifiedHead(1, 1, Keccak.Zero, Keccak.Zero), 1);
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(
            "[{\"jsonrpc\":\"2.0\",\"method\":\"eth_getBalance\",\"params\":[\"0x1234567890123456789012345678901234567890\",\"finalized\"],\"id\":1},{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":2}]"));
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;

        Task pending = RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance, clock);
        try
        {
            await source.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(90)));
            clock.Expire();
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            using MemoryStream nextRequestBody = new(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":3}"));
            using MemoryStream nextResponseBody = new();
            DefaultHttpContext next = await InvokeAsync(nextRequestBody, nextResponseBody);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status504GatewayTimeout));
                Assert.That(context.Response.Body.Length, Is.Zero);
                Assert.That(next.Response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            }
        }
        finally
        {
            source.Complete();
            await pending;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task Rpc_notification_completing_after_deadline_returns_gateway_timeout()
    {
        WaitingExecutionSource source = new(ignoreCancellation: true);
        ManualDeadlineClock clock = new();
        using RpcBackend rpc = new(source, () => new VerifiedHead(1, 1, Keccak.Zero, Keccak.Zero), 1);
        using MemoryStream requestBody = new(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"method\":\"eth_getBalance\",\"params\":[\"0x1234567890123456789012345678901234567890\",\"finalized\"]}"));
        using MemoryStream responseBody = new();
        DefaultHttpContext context = new();
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;

        Task pending = RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, NullLogger.Instance, clock);
        try
        {
            await source.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Expire();
            source.Complete();
            await pending.WaitAsync(TimeSpan.FromSeconds(10));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status504GatewayTimeout));
                Assert.That(context.Response.Body.Length, Is.Zero);
            }
        }
        finally
        {
            source.Complete();
            await pending;
        }
    }

    private static async Task<DefaultHttpContext> InvokeAsync(Stream requestBody, Stream responseBody, ILogger? logger = null)
    {
        using RpcBackend rpc = new(null!, () => throw new AssertionException("Unexpected head read."), 1);
        DefaultHttpContext context = new();
        context.Request.Body = requestBody;
        context.Response.Body = responseBody;
        await RpcTestDriver.HandleAsync(context, rpc.InvokeAsync, logger ?? NullLogger.Instance);
        return context;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));
    }

    private sealed class OversizedBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
    }

    private sealed class BlockingBody(Task release) : Stream
    {
        private readonly MemoryStream _content = new(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"eth_chainId\",\"id\":1}"));
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _content.Read(buffer, offset, count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult(true);
            await release.WaitAsync(cancellationToken);
            return await _content.ReadAsync(buffer, cancellationToken);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _content.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class WaitingExecutionSource(bool ignoreCancellation = false) : IExecutionStateSource
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Account> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public void Complete() => _result.TrySetResult(new Account(1));

        public Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            return _result.Task.WaitAsync(ignoreCancellation ? CancellationToken.None : cancellationToken);
        }

        public Task<UInt256> GetStorageAsync(VerifiedHead head, Address address, Account account, UInt256 key, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<byte[]> GetCodeAsync(Account account, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<BlockHeader> GetHeaderAsync(VerifiedHead head, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Hash256[]> GetAncestorHashesAsync(VerifiedHead head, ulong firstNumber, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Test]
    public async Task State_diagnostics_split_response_wait_and_verification(
        [Values(0, 1, 2)] int operation, [Values] bool debug)
    {
        ConcurrentQueue<string> entries = new();
        await using ExecutionPeers peers = new(1, snap1: true, logs: DiagnosticLogs(debug, entries));
        using Activity parent = new Activity("test-wallet-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        Activity? observed = null;
        peers.Ordered[0].BeforeResponse = (_, _) =>
        {
            observed = Activity.Current;
            peers.Clock.Advance(TimeSpan.FromMilliseconds(3));
            return Task.CompletedTask;
        };

        await peers.RequestSnap(operation, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
            Assert.That(Activity.Current, Is.SameAs(parent));
        }
        if (!debug)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries, Is.Empty);
                Assert.That(observed, Is.SameAs(parent));
            }
            return;
        }
        string kind = new[] { "account", "storage", "code" }[operation];
        Assert.That(observed, Is.Not.Null);
        Assert.That(observed!.Parent, Is.Not.Null);
        string response = entries.Single(entry => entry.Contains("phase=response-await"));
        string verification = entries.Single(entry => entry.Contains("phase=verification"));
        string attempt = entries.Single(entry => entry.Contains("phase=peer-attempt"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed!.OperationName, Is.EqualTo("LightClientPeerAttempt"));
            Assert.That(observed!.Parent!.OperationName, Is.EqualTo("LightClientPeerRequest"));
            Assert.That(observed!.Parent!.ParentId, Is.EqualTo(parent.Id));
            Assert.That(response, Does.Contain($"kind={kind} outcome=received").And.Contain($"elapsedMs={3d:F3}"));
            Assert.That(verification, Does.Contain($"kind={kind} outcome=verified").And.Contain($"elapsedMs={0d:F3}"));
            Assert.That(attempt, Does.Contain("outcome=completed").And.Contain($"inclusiveMs={3d:F3}"));
        }
    }

    [Test]
    public async Task Failed_state_response_or_verification_keeps_timing_and_ownership(
        [Values(0, 1, 2)] int operation, [Values] bool invalidProof)
    {
        ConcurrentQueue<string> entries = new();
        await using ExecutionPeers peers = new(2, snap1: true, logs: DiagnosticLogs(true, entries));
        if (invalidProof) peers.Ordered[0].InvalidData = true;
        else peers.Ordered[0].BeforeResponse = static (_, _) => Task.FromException(new IOException("test response failure"));

        await peers.RequestSnap(operation, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries.Count(entry => entry.Contains("phase=response-await") && entry.Contains("outcome=failed")), Is.EqualTo(invalidProof ? 0 : 1));
            Assert.That(entries.Count(entry => entry.Contains("phase=verification") && entry.Contains("outcome=failed")), Is.EqualTo(invalidProof ? 1 : 0));
            Assert.That(entries.Count(entry => entry.Contains("phase=verification") && entry.Contains("outcome=verified")), Is.EqualTo(1));
            Assert.That(entries.Count(entry => entry.Contains("phase=peer-attempt") && entry.Contains("outcome=failed")), Is.EqualTo(1));
            Assert.That(entries.Count(entry => entry.Contains("phase=peer-attempt") && entry.Contains("outcome=completed")), Is.EqualTo(1));
            Assert.That(peers.Ordered.Select(peer => peer.ResponsesDisposed), Is.EqualTo(new[] { invalidProof ? 1 : 0, 1 }));
        }
    }

    [Test]
    public async Task Cancelled_state_admission_is_timed_without_releasing_an_unowned_slot()
    {
        ConcurrentQueue<string> entries = new();
        await using ExecutionPeers peers = new(1, snap1: true, logs: DiagnosticLogs(true, entries));
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peers.Ordered[0].BeforeResponse = (_, token) => release.Task.WaitAsync(token);
        Task[] admitted = Enumerable.Range(0, 8).Select(_ => peers.Request(AllocationContexts.Snap, CancellationToken.None)).ToArray();
        using CancellationTokenSource cancel = new();
        try
        {
            for (int i = 0; i < admitted.Length; i++)
                await peers.Started.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Task queued = peers.Request(AllocationContexts.Snap, cancel.Token);
            peers.Clock.Advance(TimeSpan.FromMilliseconds(7));
            await cancel.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
            string admission = entries.Single(entry => entry.Contains("phase=admission admitted=False"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(admission, Does.Contain($"elapsedMs={7d:F3}"));
                Assert.That(peers.Counts(AllocationContexts.Snap).Sum(), Is.EqualTo(8));
            }
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(admitted);
        }
        peers.Ordered[0].BeforeResponse = null;
        await peers.Request(AllocationContexts.Snap, CancellationToken.None);
        Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(9));
    }

    [Test]
    public async Task Enabling_debug_during_a_state_response_does_not_invent_started_intervals([Values(0, 1, 2)] int operation)
    {
        ConcurrentQueue<string> entries = new();
        await using ExecutionPeers peers = new(1, snap1: true, logs: DiagnosticLogs(false, entries));
        peers.Clock.Advance(TimeSpan.FromHours(1));
        TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Activity parent = new Activity("test-wallet-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        Activity? observed = null;
        peers.Ordered[0].BeforeResponse = async (_, token) =>
        {
            observed = Activity.Current;
            waiting.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        Task request = peers.RequestSnap(operation, CancellationToken.None);
        try
        {
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            FieldInfo logger = typeof(ExecutionPeerTransport).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!;
            logger.SetValue(peers.Transport, DiagnosticLogs(true, entries).GetClassLogger<ExecutionPeerTransport>());
            Assert.That(((Nethermind.Logging.ILogger)logger.GetValue(peers.Transport)!).IsDebug, Is.True);
            peers.Clock.Advance(TimeSpan.FromMilliseconds(7));
        }
        finally
        {
            release.TrySetResult();
            await request;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries, Is.Empty);
            Assert.That(observed, Is.SameAs(parent));
            Assert.That(Activity.Current, Is.SameAs(parent));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(1));
        }

        peers.Ordered[0].BeforeResponse = null;
        peers.SetSnapState(43, 124, [0x60, 0x02, 0x60, 0x00, 0x55]);
        await peers.RequestSnap(operation, CancellationToken.None);
        string verification = entries.Single(entry => entry.Contains("phase=verification"));
        string attempt = entries.Single(entry => entry.Contains("phase=peer-attempt"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verification, Does.Contain("outcome=verified"));
            Assert.That(attempt, Does.Contain("outcome=completed"));
            Assert.That(Activity.Current, Is.SameAs(parent));
            Assert.That(peers.Ordered[0].ResponsesDisposed, Is.EqualTo(2));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Concurrent_hedged_state_diagnostics_keep_attempts_distinct_and_join_late_responses(
        [Values] bool debug, CancellationToken token)
    {
        ConcurrentQueue<string> entries = new();
        ConcurrentQueue<(Activity? Attempt, int Peer)> observed = new();
        await using ExecutionPeers peers = new(2, snap1: true, logs: DiagnosticLogs(debug, entries));
        using Activity parent = new Activity("test-wallet-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        TaskCompletionSource allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource losersCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseWinners = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseLosers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int canceled = 0;
        for (int i = 0; i < peers.Ordered.Length; i++)
        {
            int peerIndex = i;
            peers.Ordered[i].BeforeResponse = async (_, cancellation) =>
            {
                observed.Enqueue((Activity.Current, peerIndex));
                if (observed.Count == 4) allStarted.TrySetResult();
                if (peerIndex == 1)
                {
                    await releaseWinners.Task.WaitAsync(cancellation);
                    return;
                }
                using CancellationTokenRegistration registration = cancellation.Register(() =>
                {
                    if (Interlocked.Increment(ref canceled) == 2) losersCanceled.TrySetResult();
                });
                await releaseLosers.Task;
            };
        }
        Task[] requests = [peers.RequestSnap(0, token), peers.RequestSnap(1, token)];
        try
        {
            await allStarted.Task.WaitAsync(token);
            Assert.That(peers.Counts(AllocationContexts.Snap), Is.EqualTo(new[] { 2, 2 }));
            peers.Clock.Advance(TimeSpan.FromMilliseconds(3));
            releaseWinners.TrySetResult();
            await losersCanceled.Task.WaitAsync(token);
            Assert.That(requests, Is.All.Matches<Task>(request => request is { IsCompleted: false }),
                "Both shared owners must drain their late peer response before completing.");
            peers.Clock.Advance(TimeSpan.FromMilliseconds(2));
        }
        finally
        {
            releaseWinners.TrySetResult();
            releaseLosers.TrySetResult();
            await Task.WhenAll(requests);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Activity.Current, Is.SameAs(parent));
            Assert.That(peers.Ordered.Select(peer => peer.ResponsesDisposed), Is.EqualTo(new[] { 2, 2 }));
            Assert.That(peers.Pool.AllPeers.Select(peer => peer.SleepingContexts), Is.All.EqualTo(AllocationContexts.None));
        }
        if (!debug)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries, Is.Empty);
                Assert.That(observed.Select(item => item.Attempt), Is.All.SameAs(parent));
            }
            return;
        }
        Assert.That(observed.Select(item => item.Attempt?.Parent), Is.All.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed.Select(item => item.Attempt!.Id).Distinct().Count(), Is.EqualTo(4));
            Assert.That(observed.Select(item => item.Attempt!.ParentId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(entries.Count(entry => entry.Contains("phase=selection")), Is.EqualTo(2));
        }
        foreach ((Activity? captured, int peerIndex) in observed)
        {
            Activity attempt = captured!;
            Activity logical = attempt.Parent!;
            double elapsed = peerIndex == 1 ? 3 : 5;
            string outcome = peerIndex == 1 ? "completed" : "interrupted";
            string response = entries.Single(entry => entry.Contains($"id={attempt.Id} phase=response-await"));
            string verification = entries.Single(entry => entry.Contains($"id={attempt.Id} phase=verification"));
            string completedAttempt = entries.Single(entry => entry.Contains($"id={attempt.Id} parent={logical.Id} phase=peer-attempt"));
            string selection = entries.Single(entry => entry.Contains($"id={logical.Id} phase=selection"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(attempt.OperationName, Is.EqualTo("LightClientPeerAttempt"));
                Assert.That(logical.OperationName, Is.EqualTo("LightClientPeerRequest"));
                Assert.That(logical.ParentId, Is.EqualTo(parent.Id));
                Assert.That(response,
                    Does.Contain("outcome=received").And.Contain($"elapsedMs={elapsed:F3}"));
                Assert.That(verification,
                    Does.Contain("outcome=verified").And.Contain($"elapsedMs={0d:F3}"));
                Assert.That(completedAttempt,
                    Does.Contain($"peer={peers.Ordered[peerIndex].SyncPeer.Node:c}").And.Contain($"outcome={outcome}").And.Contain($"inclusiveMs={elapsed:F3}"));
                Assert.That(selection,
                    Does.Contain($"peer={peers.Ordered[1].SyncPeer.Node:c} outcome=selected"));
            }
        }
    }

    private static Nethermind.Logging.ILogManager DiagnosticLogs(bool debug, ConcurrentQueue<string> entries)
    {
        Nethermind.Logging.InterfaceLogger sink = Substitute.For<Nethermind.Logging.InterfaceLogger>();
        sink.IsDebug.Returns(debug);
        sink.When(logger => logger.Debug(Arg.Any<string>())).Do(call => entries.Enqueue(call.Arg<string>()));
        Nethermind.Logging.ILogManager logs = Substitute.For<Nethermind.Logging.ILogManager>();
        Nethermind.Logging.ILogger logger = new(sink);
        logs.GetClassLogger<ExecutionPeerTransport>().Returns(logger);
        return logs;
    }

    private static void AssertStorageSnapshot(HostedStorageSnapshot storage, Hash256 root,
        params KeyValuePair<ValueHash256, UInt256>[] expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage.Count, Is.EqualTo(expected.Length));
            Assert.That(storage.RootHash, Is.EqualTo(root));
        }
        foreach ((ValueHash256 key, UInt256 value) in expected)
        {
            bool found = storage.TryGetValue(key, out UInt256 actual);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(actual, Is.EqualTo(value));
            }
        }
    }

    private sealed class HostedPages
    {
        private readonly PatriciaTree _tree = new();
        internal readonly ValueHash256[] Paths = new ValueHash256[3];
        internal readonly Account Account;

        internal HostedPages(ExecutionPeers peers, bool commonPrefix = false)
        {
            for (int i = 0; i < Paths.Length; i++)
            {
                byte[] bytes = new byte[32];
                bytes[0] = (byte)(commonPrefix ? 0x10 + i + 1 : (i + 1) << 4);
                Paths[i] = new(bytes);
                _tree.Set(Paths[i].Bytes, Rlp.Encode((UInt256)(uint)(i + 1)));
            }
            _tree.UpdateRootHash();
            Account = peers.SnapAccount.WithChangedStorageRoot(_tree.RootHash);
            peers.Header.StateRoot = Keccak.Compute(ExecutionProofFixtures.Leaf(Keccak.Compute(ExecutionPeers.SnapAddress.Bytes),
                AccountDecoder.Instance.Encode(Account)));
            peers.Header.Hash = peers.Header.CalculateHash();
        }

        internal SlotsAndProofs Response(int index, bool omit = false, ValueHash256? start = null)
        {
            ValueHash256 first = start ?? (index == 0 ? ValueKeccak.Zero : Paths[index - 1].IncrementPath());
            ProofCollector left = new(first.Bytes.ToArray());
            ProofCollector right = new(Paths[index].Bytes.ToArray());
            _tree.Accept(left, _tree.RootHash);
            _tree.Accept(right, _tree.RootHash);
            byte[][] proofs = left.BuildResult().Concat(right.BuildResult()).DistinctBy(Keccak.Compute).ToArray();
            if (omit) proofs = proofs.Where(proof => Keccak.Compute(proof) == _tree.RootHash).ToArray();
            return new()
            {
                PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
                { new ArrayPoolList<PathWithStorageSlot>(omit ? [] : [Slot(index)]) },
                Proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(proofs)),
            };
        }

        internal SlotsAndProofs Complete() => new()
        {
            PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
            { new ArrayPoolList<PathWithStorageSlot>(Enumerable.Range(0, Paths.Length).Select(Slot).ToArray()) },
        };

        private PathWithStorageSlot Slot(int index) => new(Paths[index], Rlp.Encode((UInt256)(uint)(index + 1)));
    }

    private sealed class ExecutionPeers : IAsyncDisposable
    {
        internal ExecutionClock Clock { get; } = new();
        internal ExecutionPeerTransport Transport { get; }
        internal ISyncPeerPool Pool { get; }
        internal ExecutionPeer[] Ordered { get; }
        internal Channel<ExecutionPeer> Started { get; } = Channel.CreateUnbounded<ExecutionPeer>();
        internal BlockHeader[] Chain { get; }
        internal ConcurrentDictionary<Hash256, BlockHeader> Headers { get; } = new();
        internal BlockHeader Header => Chain[^1];
        internal VerifiedHead Head => new(2, Header.Number, Header.Hash!, Header.StateRoot!);
        internal BlockBody Body { get; }
        internal TxReceipt[] Receipts { get; } = [new() { StatusCode = 1, GasUsed = 21_000, Logs = [], Bloom = Bloom.Empty }];
        internal static readonly Address SnapAddress = new("0x1234567890123456789012345678901234567890");
        internal byte[] SnapCode { get; private set; } = null!;
        internal Account SnapAccount { get; private set; } = null!;
        internal byte[] AccountLeaf { get; private set; } = null!;
        internal byte[] StorageLeaf { get; private set; } = null!;
        internal UInt256 SnapValue { get; private set; }
        internal VerifiedHead SnapHead => new(2, Header.Number, Header.Hash!, Header.StateRoot!);
        private bool _disposed;
        private int _balRequest;
        private int _headerRequest;

        internal ExecutionPeers(int count, bool snap2 = false, byte ethVersion = 71, bool snap1 = false,
            ulong startupTimestamp = 1_800_000_000, Nethermind.Logging.ILogManager? logs = null, bool collidingIds = false, int chainLength = 3)
        {
            Transport = new("sepolia", logs ?? Nethermind.Logging.LimboLogs.Instance,
                new VerifiedHead(0, 0, KnownHashes.SepoliaGenesis, Keccak.Zero), startupTimestamp, clock: Clock);
            Body = new([new Transaction { Nonce = 1, To = Address.Zero, Value = 1, GasLimit = 21_000, GasPrice = 1, Signature = new Signature(1, 2, 27) }], [], []);
            Chain = new BlockHeader[chainLength];
            for (int i = 0; i < Chain.Length; i++)
            {
                BlockHeader header = EmptyHeader();
                header.Number = (ulong)i;
                header.Timestamp = 1_800_000_000;
                header.ParentHash = i == 0 ? Keccak.Zero : Chain[i - 1].Hash!;
                header.StateRoot = Keccak.EmptyTreeHash;
                header.TxRoot = TxTrie.CalculateRoot(Body.Transactions);
                header.ReceiptsRoot = ReceiptTrie.CalculateRoot(Transport.SpecProvider.GetSpec(header), Receipts, new ReceiptMessageDecoder());
                header.BlockAccessListHash = Keccak.Compute(new byte[] { 0xc0 });
                header.Hash = header.CalculateHash();
                Chain[i] = header;
            }
            SetSnapState(42, 123, [0x60, 0x01, 0x60, 0x00, 0x55]);
            foreach (BlockHeader header in Chain) Headers[new Hash256(header.Hash!.ValueHash256)] = header;
            Pool = Services(Transport).Resolve<ISyncPeerPool>();
            Pool.Start();
            ExecutionPeer[] peers = Enumerable.Range(0, count).Select(i => new ExecutionPeer(this, i + 1, snap2, ethVersion, snap1, collidingIds)).ToArray();
            foreach (ExecutionPeer peer in peers) Pool.AddPeer(peer.SyncPeer);
            Ordered = Pool.AllPeers.Select(info => peers.Single(peer => ReferenceEquals(peer.SyncPeer, info.SyncPeer))).ToArray();
        }

        internal void SetSnapState(UInt256 value, UInt256 balance, byte[] code)
        {
            SnapValue = value;
            SnapCode = code;
            StorageLeaf = ExecutionProofFixtures.Leaf(Keccak.Compute(((UInt256)1).ToBigEndian()), Rlp.Encode(value));
            SnapAccount = new Account(7, balance, Keccak.Compute(StorageLeaf), Keccak.Compute(SnapCode));
            AccountLeaf = ExecutionProofFixtures.Leaf(Keccak.Compute(SnapAddress.Bytes), AccountDecoder.Instance.Encode(SnapAccount));
            Header.StateRoot = Keccak.Compute(AccountLeaf);
            Header.Hash = Header.CalculateHash();
        }

        internal int[] Counts(AllocationContexts context) => Ordered.Select(peer => peer.Calls.GetValueOrDefault(context)).ToArray();
        internal int BulkRequests => Counts(AllocationContexts.Bodies).Sum() + Counts(AllocationContexts.Receipts).Sum()
            + Counts(AllocationContexts.BlockAccessLists).Sum();

        internal async Task Request(AllocationContexts context, CancellationToken token)
        {
            switch (context)
            {
                case AllocationContexts.Headers:
                    await RequestPayload(context, Interlocked.Increment(ref _headerRequest), token);
                    break;
                case AllocationContexts.Bodies:
                    Block block = await Transport.GetBlockAsync(Header, token);
                    Assert.That(block.Transactions.Select(static transaction => transaction.CalculateHash()),
                        Is.EqualTo(Body.Transactions.Select(static transaction => transaction.CalculateHash())));
                    break;
                case AllocationContexts.Receipts:
                    Assert.That(await Transport.GetReceiptsAsync(Header, token, Body.Transactions.Length), Has.Length.EqualTo(Receipts.Length));
                    break;
                case AllocationContexts.Snap:
                    ExecutionAccountProof proof = await Transport.GetProofAsync(SnapHead, SnapAddress, [], token);
                    Assert.That(proof.Account, Is.EqualTo(SnapAccount));
                    break;
                case AllocationContexts.BlockAccessLists:
                    Header.ExtraData = [(byte)++_balRequest];
                    Header.Hash = Header.CalculateHash();
                    Assert.That((await Transport.GetBlockAccessListAsync(Header, token)).WireHash, Is.EqualTo(Header.BlockAccessListHash));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(context));
            }
        }

        internal async Task RequestSnap(int operation, CancellationToken token)
        {
            switch (operation)
            {
                case 0:
                    Assert.That(await Transport.GetAccountAsync(SnapHead, SnapAddress, token), Is.EqualTo(SnapAccount));
                    break;
                case 1:
                    Assert.That(await Transport.GetStorageAsync(SnapHead, SnapAddress, SnapAccount, 1, token), Is.EqualTo(SnapValue));
                    break;
                case 2:
                    Assert.That(await Transport.GetCodeAsync(SnapAccount, token), Is.EqualTo(SnapCode));
                    break;
                case 3:
                    ExecutionAccountProof proof = await Transport.GetProofAsync(SnapHead, SnapAddress, [(UInt256)1], token);
                    ExecutionStorageProof storageProof = proof.StorageProofs.Single();
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(ExecutionProofVerifier.VerifyAccount(SnapHead.StateRoot, SnapAddress, proof.AccountProof), Is.EqualTo(SnapAccount));
                        Assert.That(ExecutionProofVerifier.VerifyStorage(SnapAccount.StorageRoot, 1, storageProof.Proof), Is.EqualTo((UInt256)42));
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }

        internal async Task RequestPayload(AllocationContexts context, int identity, CancellationToken token)
        {
            BlockHeader different = Header.Clone();
            different.ExtraData = [(byte)identity];
            different.Hash = different.CalculateHash();
            if (context == AllocationContexts.Headers)
            {
                Headers[new Hash256(different.Hash!.ValueHash256)] = different;
                Assert.That((await Transport.GetHeaderByHashAsync(different.Hash!, token)).Hash, Is.EqualTo(different.Hash));
            }
            else if (context == AllocationContexts.Bodies)
            {
                Block block = await Transport.GetBlockAsync(different, token);
                Assert.That(block.Transactions.Select(static transaction => transaction.CalculateHash()),
                    Is.EqualTo(Body.Transactions.Select(static transaction => transaction.CalculateHash())));
            }
            else if (context == AllocationContexts.Receipts)
                Assert.That(await Transport.GetReceiptsAsync(different, token, Body.Transactions.Length), Has.Length.EqualTo(Receipts.Length));
            else throw new ArgumentOutOfRangeException(nameof(context));
        }

        internal async Task RequestDirect(AllocationContexts context, CancellationToken token)
        {
            if (context == AllocationContexts.Headers)
                Assert.That(await Transport.GetAncestorHashesAsync(Head, 0, token), Is.EqualTo(Chain.Select(header => header.Hash)));
            else await Request(context, token);
        }

        internal Task<HostedStorageSnapshot> DownloadStorage(CancellationToken token) =>
            (Task<HostedStorageSnapshot>)typeof(ExecutionPeerTransport)
                .GetMethod("DownloadStorageAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Transport, [SnapHead, SnapAddress, SnapAccount, token])!;

        internal SlotsAndProofs StorageSnapshotResponse(int supplier) => new()
        {
            PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
            {
                new ArrayPoolList<PathWithStorageSlot>([new(ValueKeccak.Compute(((UInt256)1).ToBigEndian()), Rlp.Encode(SnapValue))]),
            },
            Proofs = new ByteArrayListAdapter(new TrackedResponse<byte[]>([StorageLeaf],
                () => Interlocked.Increment(ref Ordered[supplier].ResponsesDisposed))),
        };

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await Transport.DisposeAsync();
        }
    }

    private sealed class CollidingPublicKey(ReadOnlySpan<byte> bytes) : PublicKey(bytes)
    {
        public override int GetHashCode() => 0;
    }

    private sealed class ExecutionPeer
    {
        internal ISyncPeer SyncPeer { get; } = Substitute.For<ISyncPeer>();
        internal Func<AllocationContexts, CancellationToken, Task>? BeforeResponse;
        internal Func<StorageRange, CancellationToken, Task>? BeforeStorageResponse;
        internal ConcurrentDictionary<AllocationContexts, int> Calls { get; } = new();
        internal int ResponsesDisposed;
        internal bool InvalidData;
        internal byte[]? BalPayload;
        internal bool InvalidAncestors;
        internal bool DivergentAncestors;
        internal bool MissingAncestors;
        internal int AncestorCountOffset;
        internal int AncestorPageSize = 128;
        internal bool MissingReceipts;
        internal Func<TxReceipt[], TxReceipt[]>? ReceiptTransform;
        internal Func<Hash256, BlockHeader, BlockHeader>? HeaderTransform;
        internal ReadOnlyMemory<int> LastReceiptCounts;

        internal ExecutionPeer(ExecutionPeers owner, int id, bool snap2, byte ethVersion, bool snap1, bool collidingIds)
        {
            using PrivateKey key = new(((UInt256)id).ToBigEndian());
            PublicKey identity = collidingIds ? new CollidingPublicKey(key.PublicKey.Bytes) : key.PublicKey;
            SyncPeer.Id.Returns(identity);
            SyncPeer.Node.Returns(new Node(identity, "127.0.0.1", 30300 + id));
            SyncPeer.ProtocolVersion.Returns(ethVersion);
            SyncPeer.IsInitialized = true;
            BlockHeader initial = EmptyHeader();
            initial.Bloom = Bloom.Empty;
            initial.Hash = initial.CalculateHash();
            // Admission must not queue a refresh that can overwrite scripted initialization.
            Services(owner.Transport).Resolve<IBlockTree>().Insert(initial, null, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
            SyncPeer.HeadHash = initial.Hash;
            SyncPeer.GetHeadBlockHeader(Arg.Any<Hash256?>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                if (call.ArgAt<Hash256?>(0) == initial.Hash) return (BlockHeader?)initial;
                await Read(AllocationContexts.Headers, call.ArgAt<CancellationToken>(1));
                Hash256 hash = call.ArgAt<Hash256?>(0)!;
                BlockHeader header = owner.Headers.GetValueOrDefault(hash, owner.Header);
                return InvalidData ? owner.Chain[0] : HeaderTransform?.Invoke(hash, header) ?? header;
            });
            SyncPeer.GetBlockHeaders(Arg.Any<ulong>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await Read(AllocationContexts.Headers, call.ArgAt<CancellationToken>(3));
                BlockHeader[] result = owner.Chain.Skip((int)call.ArgAt<ulong>(0)).Take(Math.Min(call.ArgAt<int>(1), AncestorPageSize)).ToArray();
                if (AncestorCountOffset < 0) result = result[..^1];
                else if (AncestorCountOffset > 0) result = [.. result, result[^1]];
                if (MissingAncestors) result = [];
                if (DivergentAncestors)
                {
                    Hash256 parent = result[0].ParentHash!;
                    for (int i = 0; i < result.Length; i++)
                    {
                        BlockHeader different = result[i].Clone();
                        different.ExtraData = [0xff];
                        different.ParentHash = parent;
                        different.Hash = parent = different.CalculateHash();
                        result[i] = different;
                    }
                }
                if (InvalidAncestors)
                {
                    BlockHeader broken = EmptyHeader();
                    broken.Number = 1;
                    broken.ParentHash = Keccak.Compute("wrong parent");
                    broken.Hash = broken.CalculateHash();
                    result[1] = broken;
                }
                return (IOwnedReadOnlyList<BlockHeader>?)new TrackedResponse<BlockHeader>(result, Disposed);
            });
            SyncPeer.GetBlockBodies(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await Read(AllocationContexts.Bodies, call.ArgAt<CancellationToken>(1));
                byte[] encoded = BlockBodyDecoder.Instance.Encode(InvalidData ? new BlockBody([], [], []) : owner.Body);
                return new OwnedBlockBodies(new ResponseMemory(encoded, Disposed), [0..encoded.Length], BlockBodyDecoder.Instance);
            });
            SyncPeer.GetReceipts(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                LastReceiptCounts = call.ArgAt<ReadOnlyMemory<int>>(1);
                await Read(AllocationContexts.Receipts, call.ArgAt<CancellationToken>(2));
                return (IOwnedReadOnlyList<TxReceipt[]?>)new TrackedResponse<TxReceipt[]?>(MissingReceipts ? [] : [InvalidData ? [] : ReceiptTransform?.Invoke(owner.Receipts) ?? owner.Receipts], Disposed);
            });
            SyncPeer.GetBlockAccessLists(Arg.Any<IReadOnlyList<Hash256>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                await Read(AllocationContexts.BlockAccessLists, call.ArgAt<CancellationToken>(1));
                return (IOwnedReadOnlyList<byte[]?>)new TrackedResponse<byte[]?>([GetBalPayload()], Disposed);
            });
            if (snap1 || snap2)
            {
                ISnapSyncPeer snap = Substitute.For<ISnapSyncPeer>();
                snap.SnapProtocolVersion.Returns(snap2 ? (byte)2 : (byte)1);
                SyncPeer.TryGetSatelliteProtocol<ISnapSyncPeer>(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(call =>
                {
                    call[1] = snap;
                    return true;
                });
                snap.GetAccountRange(Arg.Any<AccountRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
                {
                    await Read(AllocationContexts.Snap, call.ArgAt<CancellationToken>(1));
                    ArrayPoolList<PathWithAccount> accounts = [with(1)];
                    ValueHash256 path = ValueKeccak.Compute(ExecutionPeers.SnapAddress.Bytes);
                    if (call.ArgAt<AccountRange>(0).StartingHash == path)
                        accounts.Add(new(path, (InvalidData ? new Account(7, 124) : owner.SnapAccount).ToStruct()));
                    return new AccountsAndProofs
                    {
                        PathAndAccounts = accounts,
                        Proofs = new ByteArrayListAdapter(new TrackedResponse<byte[]>([owner.AccountLeaf], Disposed)),
                    };
                });
                snap.GetStorageRange(Arg.Any<StorageRange>(), Arg.Any<CancellationToken>()).Returns(async call =>
                {
                    StorageRange range = call.ArgAt<StorageRange>(0);
                    CancellationToken token = call.ArgAt<CancellationToken>(1);
                    await Read(AllocationContexts.Snap, token);
                    if (BeforeStorageResponse is { } before) await before(range, token);
                    ArrayPoolList<PathWithStorageSlot> slots = [with(1)];
                    ValueHash256 path = ValueKeccak.Compute(((UInt256)1).ToBigEndian());
                    if (range.StartingHash == path)
                        slots.Add(new(path, Rlp.Encode(InvalidData ? (UInt256)43 : owner.SnapValue)));
                    return new SlotsAndProofs
                    {
                        PathsAndSlots = new ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>>(1)
                        {
                            slots,
                        },
                        Proofs = new ByteArrayListAdapter(new TrackedResponse<byte[]>([owner.StorageLeaf], Disposed)),
                    };
                });
                snap.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>()).Returns(async call =>
                {
                    await Read(AllocationContexts.Snap, call.ArgAt<CancellationToken>(1));
                    return (IByteArrayList)new ByteArrayListAdapter(new TrackedResponse<byte[]>([InvalidData ? [0xff] : owner.SnapCode], Disposed));
                });
                snap.GetBlockAccessLists(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>()).Returns(async call =>
                {
                    await Read(AllocationContexts.BlockAccessLists, call.ArgAt<CancellationToken>(1));
                    return (IByteArrayList)new ByteArrayListAdapter(new TrackedResponse<byte[]>([GetBalPayload()], Disposed));
                });
            }

            async Task Read(AllocationContexts context, CancellationToken token)
            {
                Calls.AddOrUpdate(context, 1, static (_, count) => count + 1);
                owner.Started.Writer.TryWrite(this);
                if (BeforeResponse is { } before) await before(context, token);
            }
        }

        private byte[] GetBalPayload() => BalPayload ?? (InvalidData ? [0x80] : [0xc0]);

        private void Disposed() => Interlocked.Increment(ref ResponsesDisposed);
    }

    private sealed class TrackedResponse<T>(T[] values, Action disposed) : IOwnedReadOnlyList<T>
    {
        public int Count => values.Length;
        public T this[int index] => values[index];
        public ReadOnlySpan<T> AsSpan() => values;
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)values).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Dispose() => disposed();
    }

    private sealed class ResponseMemory(byte[] bytes, Action disposed) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => bytes;
        public void Dispose() => disposed();
    }

    private sealed class ExecutionClock : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<ClockTimer> _timers = [];
        private long _ticks;
        internal Action? BeforeNextTimer;
        internal Action? AfterNextTimer;
        internal int ActiveTimerCount { get { lock (_lock) return _timers.Count; } }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_lock) return _ticks; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref BeforeNextTimer, null)?.Invoke();
            ClockTimer timer = new(this, callback, state);
            lock (_lock)
            {
                _timers.Add(timer);
                timer.Change(dueTime, period);
            }
            Interlocked.Exchange(ref AfterNextTimer, null)?.Invoke();
            return timer;
        }

        internal void Advance(TimeSpan duration)
        {
            long target = GetTimestamp() + duration.Ticks;
            while (true)
            {
                ClockTimer? next;
                lock (_lock)
                {
                    next = _timers.Where(timer => timer.Due <= target).MinBy(timer => timer.Due);
                    if (next is null) { _ticks = target; return; }
                    _ticks = next.Due;
                    next.Due = long.MaxValue;
                }
                next.Fire();
            }
        }

        private sealed class ClockTimer(ExecutionClock owner, TimerCallback callback, object? state) : ITimer
        {
            internal long Due;
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock) Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner._ticks + dueTime.Ticks;
                return true;
            }
            public void Dispose() { lock (owner._lock) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private sealed class ManualDeadlineClock : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;

        public TimeSpan DueTime { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            DueTime = dueTime;
            return new NoopTimer();
        }

        public void Expire() => _callback!(_state);

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

}
