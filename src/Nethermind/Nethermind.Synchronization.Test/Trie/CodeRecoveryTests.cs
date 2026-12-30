// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.State.Snap;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.Trie;

[NonParallelizable]
public class CodeRecoveryTests
{
    private byte[] _code = null!;
    private ValueHash256 _codeHash;

    private ISnapSyncPeer _snapSyncPeer = null!;
    private ISyncPeerPool _syncPeerPool = null!;
    private PeerInfo _peer = null!;
    private PeerInfo _secondPeer = null!;
    private PeerInfo _peerWithoutSnap = null!;
    private INodeStatsManager _stats = null!;
    private ManualTimeProvider _timeProvider = null!;
    private CodeRecovery _codeRecovery = null!;

    [SetUp]
    public void SetUp()
    {
        // Zero bytes are STOP opcodes. Keep the payload long enough for integer rate assertions to remain observable.
        _code = new byte[35];
        _codeHash = ValueKeccak.Compute(_code);

        _snapSyncPeer = Substitute.For<ISnapSyncPeer>();
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CurrentCodeResponse()));

        _peer = new(CreatePeer(TestItem.PublicKeyA, _snapSyncPeer));
        _secondPeer = new(CreatePeer(TestItem.PublicKeyB, _snapSyncPeer));
        _peerWithoutSnap = new(CreatePeer(TestItem.PublicKeyC, null));

        _syncPeerPool = Substitute.For<ISyncPeerPool>();
        _stats = Substitute.For<INodeStatsManager>();
        _timeProvider = new ManualTimeProvider();
        _codeRecovery = new CodeRecovery(_syncPeerPool, LimboLogs.Instance, _stats) { TimeProvider = _timeProvider };
    }

    [TearDown]
    public async Task TearDown() => await _syncPeerPool.DisposeAsync();

    [Test]
    public async Task can_recover_code_eth67([Range(1, 2)] int peerCount)
    {
        byte[]? response = await RecoverCode(Eth67Peers(peerCount));

        Assert.That(response, Is.EqualTo(_code));
        AssertSpeedSamples(1);
    }

    [Test]
    public async Task cannot_recover_code_eth67_no_peers()
    {
        byte[]? response = await RecoverCode(_peerWithoutSnap);

        Assert.That(response, Is.Null);
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task cannot_recover_code_eth67_empty_response()
    {
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IByteArrayList>(EmptyByteArrayList.Instance));

        byte[]? response = await RecoverCode(_peer);

        Assert.That(response, Is.Null);
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task cannot_recover_code_eth67_hash_mismatch()
    {
        byte[] wrongCode = [5, 6, 7];
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IByteArrayList>(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { wrongCode })));

        byte[]? response = await RecoverCode(_peer);

        Assert.That(response, Is.Null);
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task cannot_recover_code_when_no_peer_can_be_allocated()
    {
        _syncPeerPool.InitializedPeers.Returns([]);
        _syncPeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => NeverAllocates((CancellationToken)call[3]));

        byte[]? response = await _codeRecovery.Recover(_codeHash).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(response, Is.Null);
        AssertSpeedSamples(0);

        static async Task<SyncPeerAllocation> NeverAllocates(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return new SyncPeerAllocation(AllocationContexts.Snap);
        }
    }

    [Test]
    public async Task cannot_recover_code_when_allocation_throws()
    {
        SetupThrowingAllocation();

        byte[]? response = await _codeRecovery.Recover(_codeHash);

        Assert.That(response, Is.Null);
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task recovers_code_when_one_allocation_throws()
    {
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                return CurrentCodeResponse();
            });

        int allocations = 0;
        _syncPeerPool.InitializedPeers.Returns([_peer]);
        _syncPeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (Interlocked.Increment(ref allocations) == 1) throw new InvalidOperationException("peer pool unavailable");
                SyncPeerAllocation allocation = new((AllocationContexts)call[1]);
                allocation.AllocatePeer(_peer);
                return allocation;
            });

        byte[]? response = await _codeRecovery.Recover(_codeHash);

        Assert.That(response, Is.EqualTo(_code));
        AssertSpeedSamples(1);
    }

    [Test]
    public async Task Winning_peer_receives_exact_validated_rate()
    {
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposals = 0;
        ISnapSyncPeer delayedPeer = Substitute.For<ISnapSyncPeer>();
        _peer.SyncPeer.TryGetSatelliteProtocol(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(call =>
        {
            call[1] = delayedPeer;
            return true;
        });

        async Task<IByteArrayList> DelayedResponse()
        {
            entered.TrySetResult();
            await release.Task;
            return new CountedBytes(_code)
            {
                OnDisposed = () =>
                {
                    if (Interlocked.Increment(ref disposals) == 2) disposed.TrySetResult();
                }
            };
        }

        IByteArrayList WinningResponse()
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(7));
            return new CountedBytes(_code);
        }

        delayedPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => DelayedResponse());
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(WinningResponse()));
        SetupPeers([_peer, _secondPeer]);

        try
        {
            Assert.That(await _codeRecovery.Recover(_codeHash, cancellation.Token), Is.EqualTo(_code));
            await entered.Task.WaitAsync(cancellation.Token);
            AssertSpeedSample(_secondPeer, _code.Length / 7);
        }
        finally
        {
            release.TrySetResult();
        }

        await disposed.Task.WaitAsync(cancellation.Token);
        AssertSpeedSample(_secondPeer, _code.Length / 7);
    }

    [Test]
    public async Task Validated_recovery_disposes_transport_and_returns_only_requested_bytes([Values] bool valid)
    {
        List<CountedBytes> responses = [];
        byte[] wrongCode = (byte[])_code.Clone();
        wrongCode[^1] ^= 1;

        CountedBytes Response()
        {
            _timeProvider.Advance(TimeSpan.FromMilliseconds(5));
            CountedBytes response = new(valid ? _code : wrongCode);
            responses.Add(response);
            return response;
        }

        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IByteArrayList>(Response()));

        byte[]? result = await RecoverCode(_secondPeer);

        Assert.That(result, valid ? Is.EqualTo(_code) : Is.Null);
        if (valid) AssertSpeedSample(_secondPeer, _code.Length / 5);
        else AssertSpeedSamples(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses.Count, Is.EqualTo(3));
            Assert.That(responses.Select(response => response.DisposeCalls), Is.EqualTo(new[] { 1, 1, 1 }));
        }
    }

    [Test]
    public async Task Public_two_argument_constructors_recover_without_stats()
    {
        SetupPeers([_peer]);
        CodeRecovery recovery = new(_syncPeerPool, LimboLogs.Instance);

        Assert.That(await recovery.Recover(_codeHash), Is.EqualTo(_code));
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task Cancelled_recovery_ignores_valid_late_data_and_records_no_sample()
    {
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return CurrentCodeResponse();
        });
        SetupPeers([_peer]);

        Task<byte[]?> recovery = _codeRecovery.Recover(_codeHash, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            release.TrySetResult();
            Assert.That(await recovery.WaitAsync(TimeSpan.FromSeconds(10)), Is.Null);
        }
        finally
        {
            release.TrySetResult();
        }

        AssertSpeedSamples(0);
    }

    [Test]
    public async Task Code_recovery_preserves_a_verified_winner_before_cancellation([Values] bool cancelBeforeResult)
    {
        using CancellationTokenSource cancellation = new();
        int allocations = 0;
        _syncPeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++allocations == 2) cancellation.Cancel();
                SyncPeerAllocation allocation = new((AllocationContexts)call[1]);
                allocation.AllocatePeer(_peer);
                return allocation;
            });
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (cancelBeforeResult) cancellation.Cancel();
                return Task.FromResult<IByteArrayList>(CurrentCodeResponse());
            });

        byte[]? result = await _codeRecovery.Recover(_codeHash, cancellation.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancellation.IsCancellationRequested, Is.True);
            Assert.That(allocations, Is.EqualTo(3));
            Assert.That(result, cancelBeforeResult ? Is.Null : Is.EqualTo(_code));
        }
        AssertSpeedSamples(cancelBeforeResult ? 0 : 1);
    }

    [Test]
    public async Task Hash_validated_empty_code_records_no_sample()
    {
        _code = [];
        _codeHash = ValueKeccak.Compute(_code);

        Assert.That(await RecoverCode(_peer), Is.Empty);
        AssertSpeedSamples(0);
    }

    [Test]
    public async Task Transport_failure_records_no_recovery_sample([Values] bool timeout)
    {
        Exception failure = timeout ? new TimeoutException() : new InvalidOperationException("transport unavailable");
        _snapSyncPeer.GetByteCodes(Arg.Any<IReadOnlyList<ValueHash256>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IByteArrayList>(failure));

        Assert.That(await RecoverCode(_peer), Is.Null);
        AssertSpeedSamples(0);
    }

    private IByteArrayList CurrentCodeResponse() =>
        new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { _code });

    private static ISyncPeer CreatePeer(PublicKey publicKey, ISnapSyncPeer? snapSyncPeer)
    {
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Node.Returns(new Node(publicKey, "127.0.0.1", 30303));
        peer.ProtocolVersion.Returns(EthVersions.Eth67);
        if (snapSyncPeer is not null)
        {
            peer.TryGetSatelliteProtocol(Protocol.Snap, out Arg.Any<ISnapSyncPeer?>()).Returns(call =>
            {
                call[1] = snapSyncPeer;
                return true;
            });
        }

        return peer;
    }

    private void SetupPeers(PeerInfo[] peers)
    {
        _syncPeerPool.InitializedPeers.Returns(peers);
        int allocated = -1;
        _syncPeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            SyncPeerAllocation allocation = new((AllocationContexts)call[1]);
            allocation.AllocatePeer(peers[Interlocked.Increment(ref allocated) % peers.Length]);
            return allocation;
        });
    }

    private void SetupThrowingAllocation()
    {
        _syncPeerPool.InitializedPeers.Returns([_peer]);
        _syncPeerPool.Allocate(Arg.Any<IPeerAllocationStrategy>(), Arg.Any<AllocationContexts>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<SyncPeerAllocation>(_ => throw new InvalidOperationException("peer pool unavailable"));
    }

    private Task<byte[]?> RecoverCode(params PeerInfo[] peers)
    {
        SetupPeers(peers);
        return _codeRecovery.Recover(_codeHash);
    }

    private PeerInfo[] Eth67Peers(int count) => count == 1 ? [_peer] : [_peer, _secondPeer];

    private void AssertSpeedSamples(int count)
    {
        if (count > 0)
            _stats.Received(count).ReportTransferSpeedEvent(Arg.Any<Node>(), TransferSpeedType.SnapRanges, Arg.Any<long>());
        Assert.That(_stats.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(INodeStatsManager.ReportTransferSpeedEvent)), Is.EqualTo(count));
    }

    private void AssertSpeedSample(PeerInfo peer, long rate)
    {
        _stats.Received(1).ReportTransferSpeedEvent(peer.SyncPeer.Node, TransferSpeedType.SnapRanges, rate);
        Assert.That(_stats.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(INodeStatsManager.ReportTransferSpeedEvent)), Is.EqualTo(1));
    }

    private sealed class CountedBytes(params byte[][] bytes) : IByteArrayList
    {
        public Action? OnDisposed { get; init; }
        public int DisposeCalls { get; private set; }
        public int Count => bytes.Length;
        public ReadOnlySpan<byte> this[int index] => bytes[index];

        public void Dispose()
        {
            DisposeCalls++;
            OnDisposed?.Invoke();
        }
    }
}
