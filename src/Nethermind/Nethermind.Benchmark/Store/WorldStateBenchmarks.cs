// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;

namespace Nethermind.Benchmarks.Store;

public class WorldStateBenchmarks
{
    private IContainer _container = null!;
    private IWorldState _globalWorldState = null!;
    private IWorldStateScopeProvider _scopeProvider = null!;
    private readonly LocalMetrics _scopeMetrics = new();

    private const int _accountCount = 1024 * 4;
    private const int _contractCount = 128;
    private const int _slotsCount = _contractCount * 128;
    private const int _bigContractSlotsCount = 1024 * 4;
    private const int _loopSize = 1024 * 10;

    private Address[] _accounts = null!;
    private Address[] _contracts = null!;
    private (Address Account, UInt256 Slot)[] _slots = null!;
    private Address _bigContract = null!;
    private UInt256[] _bigContractSlots = null!;
    private IReleaseSpec _releaseSpec = new Prague();
    private BlockHeader _baseBlock = null!;

    [GlobalSetup]
    public void Setup()
    {
        // Note: The whole thing is in pruning cache, so the KV db is not touched in this benchmark.
        // Prewarm caches are disabled as nothing clears the cross-block PreBlockCaches here, which would
        // otherwise serve stale nulls cached during setup instead of exercising the state backend.
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(
                new BlocksConfig { PreWarming = PreWarmMode.None },
                new FlatDbConfig { Enabled = true }))
            .Build();

        IWorldState worldState = _globalWorldState = _container.Resolve<IMainProcessingContext>().WorldState;
        _scopeProvider = _container.Resolve<IWorldStateManager>().GlobalWorldState;
        using IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis);

        Random rand = new(0);
        byte[] randomBuffer = new byte[20];
        _accounts = new Address[_accountCount];
        for (int i = 0; i < _accountCount; i++)
        {
            rand.NextBytes(randomBuffer);
            Address account = new(randomBuffer.ToArray());
            worldState.AddToBalanceAndCreateIfNotExists(account, (UInt256)rand.NextInt64() + 1, _releaseSpec);
            _accounts[i] = account;
        }

        _contracts = new Address[_contractCount];
        for (int i = 0; i < _contractCount; i++)
        {
            rand.NextBytes(randomBuffer);
            Address account = new(randomBuffer.ToArray());
            worldState.AddToBalanceAndCreateIfNotExists(account, (UInt256)rand.NextInt64() + 1, _releaseSpec);
            _contracts[i] = account;
        }

        _slots = new (Address, UInt256)[_slotsCount];
        for (int i = 0; i < _slotsCount; i++)
        {
            Address account = _contracts[rand.Next(0, _contracts.Length)];
            UInt256 slot = (UInt256)rand.NextInt64();
            rand.NextBytes(randomBuffer);
            worldState.Set(new StorageCell(account, slot), new UInt256(randomBuffer, isBigEndian: true));
            _slots[i] = (account, slot);
        }

        rand.NextBytes(randomBuffer);
        _bigContract = new Address(randomBuffer.ToArray());
        worldState.AddToBalanceAndCreateIfNotExists(_bigContract, 1, _releaseSpec);
        _bigContractSlots = new UInt256[_bigContractSlotsCount];
        for (int i = 0; i < _bigContractSlotsCount; i++)
        {
            UInt256 slot = (UInt256)rand.NextInt64();
            rand.NextBytes(randomBuffer);
            _bigContractSlots[i] = slot;
            worldState.Set(new StorageCell(_bigContract, slot), new UInt256(randomBuffer, isBigEndian: true));
        }

        worldState.Commit(_releaseSpec);
        worldState.CommitTree(0);
        worldState.Reset();
        _baseBlock = Build.A.BlockHeader.WithStateRoot(worldState.StateRoot).TestObject;
    }

    [GlobalCleanup]
    public void Teardown() => _container.Dispose();

    [Benchmark]
    public void ScopeAccountRead()
    {
        Random rand = new(1);
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);

        for (int i = 0; i < _loopSize; i++)
        {
            scope.Get(_accounts[rand.Next(0, _accounts.Length)]);
        }
    }

    [Benchmark]
    public void ScopeSlotRead()
    {
        Random rand = new(1);
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);

        for (int i = 0; i < _loopSize; i++)
        {
            (Address Account, UInt256 Slot) slot = _slots[rand.Next(0, _slots.Length)];
            scope.CreateStorageTree(slot.Account).Get(in slot.Slot, out _);
        }
    }

    [Benchmark]
    public void ScopeSameContractRead()
    {
        Random rand = new(1);
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);
        IWorldStateScopeProvider.IStorageTree storageTree = scope.CreateStorageTree(_bigContract);

        for (int i = 0; i < _loopSize; i++)
        {
            storageTree.Get(in _bigContractSlots[rand.Next(0, _bigContractSlots.Length)], out _);
        }
    }

    // *FirstRead benchmarks read each key exactly once per scope, so the world state's intra-block
    // cache never hits and every op pays the full backend lookup — unlike the random-sampling
    // benchmarks where repeat reads are served from StateProvider/PersistentStorageProvider caches.
    [Benchmark]
    public void ScopeAccountFirstRead()
    {
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);

        for (int i = 0; i < _accounts.Length; i++)
        {
            scope.Get(_accounts[i]);
        }
    }

    [Benchmark]
    public void ScopeSlotFirstRead()
    {
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);

        for (int i = 0; i < _slots.Length; i++)
        {
            (Address Account, UInt256 Slot) slot = _slots[i];
            scope.CreateStorageTree(slot.Account).Get(in slot.Slot, out _);
        }
    }

    [Benchmark]
    public void ScopeSameContractFirstRead()
    {
        using IWorldStateScopeProvider.IScope scope = _scopeProvider.BeginScope(_baseBlock, _scopeMetrics);
        IWorldStateScopeProvider.IStorageTree storageTree = scope.CreateStorageTree(_bigContract);

        for (int i = 0; i < _bigContractSlots.Length; i++)
        {
            storageTree.Get(in _bigContractSlots[i], out _);
        }
    }

    [Benchmark]
    public void AccountFirstRead()
    {
        IWorldState worldState = _globalWorldState;
        using IDisposable _ = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _accounts.Length; i++)
        {
            worldState.GetBalance(_accounts[i]);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void SlotFirstRead()
    {
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _slots.Length; i++)
        {
            (Address Account, UInt256 Slot) slot = _slots[i];
            worldState.Get(new StorageCell(slot.Account, slot.Slot), out _);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void SameContractFirstRead()
    {
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _bigContractSlots.Length; i++)
        {
            worldState.Get(new StorageCell(_bigContract, _bigContractSlots[i]), out _);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void AccountRead()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable _ = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _loopSize; i++)
        {
            worldState.GetBalance(_accounts[rand.Next(0, _accounts.Length)]);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void AccountReadWrite()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable _ = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _loopSize; i++)
        {
            if (rand.NextDouble() < 0.5)
            {
                worldState.GetBalance(_accounts[rand.Next(0, _accounts.Length)]);
            }
            else
            {
                worldState.AddToBalance(_accounts[rand.Next(0, _accounts.Length)], 1, _releaseSpec);
            }
        }

        worldState.Commit(_releaseSpec);
        worldState.CommitTree(1);
        worldState.Reset();
    }

    [Benchmark]
    public void SlotRead()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _loopSize; i++)
        {
            (Address Account, UInt256 Slot) slot = _slots[rand.Next(0, _slots.Length)];
            worldState.Get(new StorageCell(slot.Account, slot.Slot), out _);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void SlotReadWrite()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);
        byte[] randomBuffer = new byte[20];

        for (int i = 0; i < _loopSize; i++)
        {
            (Address Account, UInt256 Slot) slot = _slots[rand.Next(0, _slots.Length)];
            if (rand.NextDouble() < 0.5)
            {
                worldState.Get(new StorageCell(slot.Account, slot.Slot), out _);
            }
            else
            {
                rand.NextBytes(randomBuffer);
                worldState.Set(new StorageCell(slot.Account, slot.Slot), new UInt256(randomBuffer, isBigEndian: true));
            }
        }

        worldState.Commit(_releaseSpec);
        worldState.CommitTree(1);
        worldState.Reset();
    }

    [Benchmark]
    public void SameContractRead()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);

        for (int i = 0; i < _loopSize; i++)
        {
            UInt256 slot = _bigContractSlots[rand.Next(0, _bigContractSlots.Length)];
            worldState.Get(new StorageCell(_bigContract, slot), out _);
        }

        worldState.Reset();
    }

    [Benchmark]
    public void SameContractReadWrite()
    {
        Random rand = new(1);
        IWorldState worldState = _globalWorldState;
        using IDisposable scope = worldState.BeginScope(_baseBlock);
        byte[] randomBuffer = new byte[20];

        for (int i = 0; i < _loopSize; i++)
        {
            UInt256 slot = _bigContractSlots[rand.Next(0, _bigContractSlots.Length)];
            if (rand.NextDouble() < 0.5)
            {
                worldState.Get(new StorageCell(_bigContract, slot), out _);
            }
            else
            {
                rand.NextBytes(randomBuffer);
                worldState.Set(new StorageCell(_bigContract, slot), new UInt256(randomBuffer, isBigEndian: true));
            }
        }

        worldState.Commit(_releaseSpec);
        worldState.CommitTree(1);
        worldState.Reset();
    }
}
