// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Facade.Test.Simulate;

[Parallelizable(ParallelScope.All)]
public class SimulateReadOnlyBlocksProcessingEnvPoolTests
{
    [Test]
    public void Begin_AtActiveCap_ThrowsConcurrencyLimitReached()
    {
        FakeEnvFactory factory = new();
        using SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: 2);

        SimulateReadOnlyBlocksProcessingEnvPool.PooledScope a = pool.Begin(null);
        SimulateReadOnlyBlocksProcessingEnvPool.PooledScope b = pool.Begin(null);
        try
        {
            Assert.That(() => pool.Begin(null).Dispose(), Throws.TypeOf<ConcurrencyLimitReachedException>());
            Assert.That(factory.Created, Is.EqualTo(2), "factory must not run when the cap is already reached");
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }

    [Test]
    public void ConcurrentRenters_GetIndependentEnvs()
    {
        const int n = 4;
        FakeEnvFactory factory = new();
        using SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: n);

        ConcurrentBag<SimulateReadOnlyBlocksProcessingScope> scopes = [];
        using Barrier barrier = new(n);
        Thread[] threads = new Thread[n];
        for (int i = 0; i < n; i++)
        {
            threads[i] = new Thread(() =>
            {
                SimulateReadOnlyBlocksProcessingEnvPool.PooledScope pooled = pool.Begin(null);
                try
                {
                    scopes.Add(pooled.Scope);
                    barrier.SignalAndWait(TimeSpan.FromSeconds(30));
                }
                finally
                {
                    pooled.Dispose();
                }
            });
        }

        foreach (Thread t in threads) t.Start();
        foreach (Thread t in threads) t.Join();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Created, Is.EqualTo(n), "each renter held concurrently forced a distinct env");
            Assert.That(new HashSet<SimulateReadOnlyBlocksProcessingScope>(scopes), Has.Count.EqualTo(n), "every concurrent renter got an independent scope");
        }
    }

    [Test]
    public void Rent_AfterRelease_RestoresSlot([Values] bool poison)
    {
        FakeEnvFactory factory = new(throwOnBegin: poison);
        using SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: 1);

        if (poison)
        {
            Assert.That(() => pool.Begin(null).Dispose(), Throws.TypeOf<InvalidOperationException>());
            Assert.That(factory.DisposedCount, Is.EqualTo(1), "a poisoned env is dropped, not returned to the pool");
            factory.SetThrowOnBegin(false);
        }
        else
        {
            pool.Begin(null).Dispose();
        }

        Assert.That(() => pool.Begin(null).Dispose(), Throws.Nothing);
    }

    [Test]
    public void Dispose_DisposesTrackedEnvs([Values] bool stillRented)
    {
        FakeEnvFactory factory = new();
        SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: 2);

        SimulateReadOnlyBlocksProcessingEnvPool.PooledScope scope = pool.Begin(null);
        if (!stillRented) scope.Dispose();

        pool.Dispose();
        Assert.That(factory.DisposedCount, Is.EqualTo(1));

        if (stillRented)
        {
            scope.Dispose();
            Assert.That(factory.DisposedCount, Is.EqualTo(1), "returning a rented env after shutdown is a no-op");
        }
    }

    [Test]
    public void SequentialRenters_ReuseEnvAndRebegin()
    {
        FakeEnvFactory factory = new();
        using SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: 2);

        pool.Begin(null).Dispose();
        pool.Begin(null).Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Created, Is.EqualTo(1), "sequential rents reuse the idle env instead of growing");
            Assert.That(factory.Envs[0].BeginCount, Is.EqualTo(2), "each rent re-begins the env, resetting its temp state");
        }
    }

    [Test]
    public void Release_ClearsRequestStoresBlockHashesAndCalls()
    {
        FakeEnvFactory factory = new();
        using SimulateReadOnlyBlocksProcessingEnvPool pool = new(factory.Create, maxConcurrent: 1);

        SimulateReadOnlyBlocksProcessingEnvPool.PooledScope scope = pool.Begin(null);
        scope.Scope.SimulateRequestState.Calls = [new TransactionWithSourceDetails { Transaction = Build.A.Transaction.TestObject }];
        scope.Dispose();

        using (Assert.EnterMultipleScope())
        {
            factory.Envs[0].RequestStore.Received(1).ClearCache();
            factory.Envs[0].BlockhashCache.Received(1).Clear();
            Assert.That(factory.Envs[0].RequestState.Calls, Is.Empty);
        }
    }

    private sealed class FakeEnvFactory(bool throwOnBegin = false)
    {
        private bool _throwOnBegin = throwOnBegin;
        private readonly object _envsLock = new();

        public List<FakeEnv> Envs { get; } = [];

        public int Created => Envs.Count;

        public int DisposedCount
        {
            get
            {
                int n = 0;
                foreach (FakeEnv env in Envs) if (env.IsDisposed) n++;
                return n;
            }
        }

        public ISimulateReadOnlyBlocksProcessingEnv Create()
        {
            FakeEnv env = new(_throwOnBegin);
            lock (_envsLock) Envs.Add(env);
            return env;
        }

        public void SetThrowOnBegin(bool value) => _throwOnBegin = value;
    }

    private sealed class FakeEnv(bool throwOnBegin) : ISimulateReadOnlyBlocksProcessingEnv, IDisposable
    {
        public bool IsDisposed { get; private set; }
        public int BeginCount { get; private set; }
        public IClearableCache RequestStore { get; } = Substitute.For<IClearableCache>();
        public IBlockhashCache BlockhashCache { get; } = Substitute.For<IBlockhashCache>();
        public SimulateRequestState RequestState { get; } = new();

        public SimulateReadOnlyBlocksProcessingScope Begin(BlockHeader? baseBlock)
        {
            BeginCount++;
            if (throwOnBegin) throw new InvalidOperationException("simulated begin failure");
            return new SimulateReadOnlyBlocksProcessingScope(
                null!, null!, null!, null!, RequestState, null!,
                Substitute.For<IReadOnlyDbProvider>(),
                BlockhashCache,
                new NoopDisposable(),
                [RequestStore]);
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
