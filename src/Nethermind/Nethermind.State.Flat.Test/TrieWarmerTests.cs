// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.ScopeProvider;
using NSubstitute;
using NSubstitute.Exceptions;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

[TestFixture]
public class TrieWarmerTests
{
    private static readonly TestCaseData[] SlotJobCases =
    [
        new TestCaseData(SlotPushMode.Spmc, false).SetName("PushSlotJob_CallsWarmUpStorageTrie"),
        new TestCaseData(SlotPushMode.Mpmc, false).SetName("PushSlotJobMpmc_CallsWarmUpStorageTrie"),
        new TestCaseData(SlotPushMode.Spmc, true).SetName("PushSlotJob_PassesTheDeleteFlagThrough"),
        new TestCaseData(SlotPushMode.Mpmc, true).SetName("PushSlotJobMpmc_PassesTheDeleteFlagThrough")
    ];

    private ILogManager _logManager = null!;
    private FlatDbConfig _config = null!;

    [SetUp]
    public void SetUp()
    {
        _logManager = LimboLogs.Instance;
        _config = new FlatDbConfig { TrieWarmerWorkerCount = 2 };
    }


    [Test]
    public async Task PushAddressJob_CallsWarmUpStateTrie([Values(0, 5)] int threadNice)
    {
        _config.TrieWarmerThreadNice = threadNice;
        await using TrieWarmer warmer = new(_logManager, _config);

        TaskCompletionSource<string?> threadName = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITrieWarmer.IAddressWarmer addressWarmer = Substitute.For<ITrieWarmer.IAddressWarmer>();
        addressWarmer.WarmUpStateTrie(Arg.Any<Address>(), Arg.Any<int>()).Returns(_ =>
        {
            threadName.TrySetResult(Thread.CurrentThread.Name);
            return true;
        });
        Address address = new("0x1234567890123456789012345678901234567890");

        warmer.PushAddressJob(addressWarmer, address, sequenceId: 1);

        string? warmedOn = await threadName.Task.WaitAsync(TimeSpan.FromSeconds(10));
        addressWarmer.Received().WarmUpStateTrie(address, 1);
        Assert.That(warmedOn, threadNice > 0 ? Is.EqualTo("Trie warmer") : Is.Not.EqualTo("Trie warmer"));
    }

    [TestCaseSource(nameof(SlotJobCases))]
    public async Task PushSlotJob_CallsWarmUpStorageTrie(SlotPushMode slotPushMode, bool isDelete)
    {
        TrieWarmer warmer = new(_logManager, _config);

        ITrieWarmer.IStorageWarmer storageWarmer = Substitute.For<ITrieWarmer.IStorageWarmer>();
        UInt256 index = 42;

        bool enqueued = slotPushMode == SlotPushMode.Spmc
            ? warmer.PushSlotJob(storageWarmer, index, sequenceId: 5, isDelete)
            : warmer.PushSlotJobMpmc(storageWarmer, index, sequenceId: 5, isDelete);

        Assert.That(enqueued, Is.True);
        await Eventually.AssertAsync<ReceivedCallsException>(() => storageWarmer.Received().WarmUpStorageTrie(index, 5, isDelete));

        await warmer.DisposeAsync();
    }

    [Test]
    public async Task PushAddressJob_PassesCorrectSequenceId()
    {
        TrieWarmer warmer = new(_logManager, _config);

        ITrieWarmer.IAddressWarmer addressWarmer = Substitute.For<ITrieWarmer.IAddressWarmer>();
        Address address = new("0x1111111111111111111111111111111111111111");

        warmer.PushAddressJob(addressWarmer, address, sequenceId: 999);

        await Eventually.AssertAsync<ReceivedCallsException>(() => addressWarmer.Received().WarmUpStateTrie(address, 999));

        await warmer.DisposeAsync();
    }

    [Test]
    public async Task PushAddressJob_AfterProcessorIdle_ProcessesNextJob()
    {
        TrieWarmer warmer = new(_logManager, _config);
        CountingAddressWarmer addressWarmer = new();
        Address address = new("0x2222222222222222222222222222222222222222");

        Assert.That(warmer.PushAddressJob(addressWarmer, address, sequenceId: 1), Is.True);
        await WaitForConditionAsync(() => addressWarmer.Calls == 1, "addressWarmer.Calls should be 1");

        await Task.Delay(50);

        Assert.That(warmer.PushAddressJob(addressWarmer, address, sequenceId: 2), Is.True);
        await WaitForConditionAsync(() => addressWarmer.Calls == 2, "addressWarmer.Calls should be 2");

        await warmer.DisposeAsync();
    }

    [Test]
    public async Task PushSlotJobMpmc_Bursts_FanOutWithoutExceedingWorkerCount()
    {
        const int WorkerCount = 4;
        const int JobCount = 16;

        _config.TrieWarmerWorkerCount = WorkerCount;
        TrieWarmer warmer = new(_logManager, _config);
        using BlockingStorageWarmer storageWarmer = new(parallelismTarget: 2);

        try
        {
            for (int i = 0; i < JobCount; i++)
            {
                UInt256 index = (uint)i;
                Assert.That(warmer.PushSlotJobMpmc(storageWarmer, index, sequenceId: i, isDelete: false), Is.True);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(storageWarmer.WaitForParallelism(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(storageWarmer.MaxConcurrency, Is.GreaterThan(1));
            }
            Assert.That(storageWarmer.MaxConcurrency, Is.LessThanOrEqualTo(WorkerCount));

            storageWarmer.Release();
            await WaitForConditionAsync(() => storageWarmer.Calls == JobCount, $"storageWarmer.Calls should be {JobCount}");
        }
        finally
        {
            storageWarmer.Release();
            await warmer.DisposeAsync();
        }
    }

    [Test]
    public async Task PushSlotJobMpmc_WithOneBusyProcessor_WakesIdleProcessorForSinglePendingJob()
    {
        _config.TrieWarmerWorkerCount = 2;
        TrieWarmer warmer = new(_logManager, _config);
        using BlockingStorageWarmer storageWarmer = new(parallelismTarget: 2);
        UInt256 firstIndex = 1;
        UInt256 secondIndex = 2;

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(warmer.PushSlotJobMpmc(storageWarmer, firstIndex, sequenceId: 1, isDelete: false), Is.True);
                Assert.That(storageWarmer.WaitForFirstCall(TimeSpan.FromSeconds(5)), Is.True);

                Assert.That(warmer.PushSlotJobMpmc(storageWarmer, secondIndex, sequenceId: 2, isDelete: false), Is.True);
                Assert.That(storageWarmer.WaitForParallelism(TimeSpan.FromSeconds(5)), Is.True);
            }
        }
        finally
        {
            storageWarmer.Release();
            await warmer.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_RejectsNewJobs()
    {
        TrieWarmer warmer = new(_logManager, _config);
        await warmer.DisposeAsync();

        ITrieWarmer.IAddressWarmer addressWarmer = Substitute.For<ITrieWarmer.IAddressWarmer>();
        ITrieWarmer.IStorageWarmer storageWarmer = Substitute.For<ITrieWarmer.IStorageWarmer>();
        Address address = new("0x3333333333333333333333333333333333333333");
        UInt256 index = 44;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmer.PushAddressJob(addressWarmer, address, sequenceId: 1), Is.False);
            Assert.That(warmer.PushSlotJob(storageWarmer, index, sequenceId: 2, isDelete: false), Is.False);
            Assert.That(warmer.PushSlotJobMpmc(storageWarmer, index, sequenceId: 3, isDelete: false), Is.False);
        }

        addressWarmer.DidNotReceive().WarmUpStateTrie(Arg.Any<Address>(), Arg.Any<int>());
        storageWarmer.DidNotReceive().WarmUpStorageTrie(Arg.Any<UInt256>(), Arg.Any<int>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DisposeAsync_DrainsAcceptedJobs()
    {
        TrieWarmer warmer = new(_logManager, _config);
        using BlockingStorageWarmer storageWarmer = new(parallelismTarget: 1);
        UInt256 index = 45;

        Assert.That(warmer.PushSlotJobMpmc(storageWarmer, index, sequenceId: 1, isDelete: false), Is.True);

        Task disposeTask = warmer.DisposeAsync().AsTask();

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storageWarmer.WaitForFirstCall(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(disposeTask.IsCompleted, Is.False);
            }
            storageWarmer.Release();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(storageWarmer.Calls, Is.EqualTo(1));
        }
        finally
        {
            storageWarmer.Release();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class CountingAddressWarmer : ITrieWarmer.IAddressWarmer
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool WarmUpStateTrie(Address address, int sequenceId)
        {
            Interlocked.Increment(ref _calls);
            return true;
        }
    }

    private sealed class BlockingStorageWarmer(int parallelismTarget) : ITrieWarmer.IStorageWarmer, IDisposable
    {
        private readonly ManualResetEventSlim _firstCall = new(initialState: false);
        private readonly ManualResetEventSlim _parallelismReached = new(initialState: false);
        private readonly ManualResetEventSlim _release = new(initialState: false);

        private int _calls;
        private int _currentConcurrency;
        private int _maxConcurrency;

        public int Calls => Volatile.Read(ref _calls);

        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public bool WaitForFirstCall(TimeSpan timeout) => _firstCall.Wait(timeout);

        public bool WaitForParallelism(TimeSpan timeout) => _parallelismReached.Wait(timeout);

        public void Release() => _release.Set();

        public bool WarmUpStorageTrie(UInt256 index, int sequenceId, bool isDelete)
        {
            int currentConcurrency = Interlocked.Increment(ref _currentConcurrency);
            UpdateMaxConcurrency(currentConcurrency);

            Interlocked.Increment(ref _calls);
            _firstCall.Set();
            if (currentConcurrency >= parallelismTarget)
            {
                _parallelismReached.Set();
            }

            _release.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Decrement(ref _currentConcurrency);
            return true;
        }

        public void Dispose()
        {
            _firstCall.Dispose();
            _parallelismReached.Dispose();
            _release.Dispose();
        }

        private void UpdateMaxConcurrency(int currentConcurrency)
        {
            while (true)
            {
                int currentMax = Volatile.Read(ref _maxConcurrency);
                if (currentConcurrency <= currentMax) return;
                if (Interlocked.CompareExchange(ref _maxConcurrency, currentConcurrency, currentMax) == currentMax) return;
            }
        }
    }

    public enum SlotPushMode
    {
        Spmc,
        Mpmc
    }

    [TestCase(1, 1)]
    [TestCase(2, 3)]
    [TestCase(4, 6)]
    [TestCase(8, 12)]
    [TestCase(12, 12)]
    [TestCase(16, 12)]
    [TestCase(20, 15)]
    [TestCase(30, 22)]
    [TestCase(64, 48)]
    public void DefaultWorkerCount_FollowsProcessorCount(int processorCount, int expected) =>
        Assert.That(TrieWarmer.DefaultWorkerCount(processorCount), Is.EqualTo(expected));

    private static async Task WaitForConditionAsync(Func<bool> condition, string message, int timeoutMs = 1000)
    {
        int delay = 10;
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(delay);
            elapsed += delay;
        }
        Assert.Fail(message);
    }
}
