// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using BenchmarkDotNet.Attributes;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.State;

namespace Nethermind.Benchmarks.State;

[MemoryDiagnoser]
public class FlatBalApplyBenchmarks
{
    private const int Accounts = 32;
    private const int Writes = 32;
    private const int Reads = 256;
    private IContainer _container = null!;
    private IWorldStateScopeProvider _scopes = null!;
    private BlockHeader _parent = null!;
    private ReadOnlyBlockAccessList _bal = null!;
    private readonly LocalMetrics _metrics = new();

    [GlobalSetup]
    public void Setup()
    {
        _container = new ContainerBuilder().AddModule(new TestNethermindModule(
            new BlocksConfig { PreWarming = PreWarmMode.None },
            new FlatDbConfig { Enabled = true, WarmReadConcurrency = 4 }))
            .Map<IWorldStateScopeProvider, IWorldStateManager>(manager => manager.GlobalWorldState).Build();
        IWorldState state = _container.Resolve<IWorldState>();
        _scopes = _container.Resolve<IWorldStateScopeProvider>();
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            ReadOnlyAccountChanges[] accounts = new ReadOnlyAccountChanges[Accounts];
            for (int i = 0; i < Accounts; i++)
            {
                Address address = new((i + 1).ToString("x40"));
                state.CreateAccount(address, 100, 1);
                for (int j = 0; j < Writes + Reads; j++) state.Set(new StorageCell(address, (UInt256)j), UInt256.One);
                accounts[i] = new(address, Enumerable.Range(0, Writes)
                    .Select(j => new ReadOnlySlotChanges((UInt256)j, [new StorageChange(1, 2)])).ToArray(),
                    Enumerable.Range(Writes, Reads).Select(j => (UInt256)j).ToArray(), [], [], []);
            }
            state.Commit(Amsterdam.Instance, isGenesis: true);
            state.CommitTree(0);
            _parent = Build.A.BlockHeader.WithStateRoot(state.StateRoot).WithNumber(0).TestObject;
            _bal = new(accounts, Accounts * (1 + Writes + Reads));
        }
        Hash256 expected = Apply(false);
        if (expected == _parent.StateRoot || Apply(true) != expected) throw new InvalidOperationException("State roots differ.");
    }

    [Benchmark(Baseline = true)]
    public Hash256 WaitForAllSlotReads() => Apply(false);

    [Benchmark]
    public Hash256 WaitForAccounts() => Apply(true);

    private Hash256 Apply(bool overlap)
    {
        if (!_scopes.TryBeginScope(_parent, _metrics, out IWorldStateScopeProvider.IScope? scope))
            throw new InvalidOperationException("Parent state is unavailable.");
        using (scope)
        {
            Sink sink = new(overlap);
            Task complete = scope.HintBal(_bal, sink);
            if (sink.AccountsReady is { } ready)
            {
                Task.WhenAny(ready.Task, complete).GetAwaiter().GetResult().GetAwaiter().GetResult();
            }
            else complete.GetAwaiter().GetResult();
            scope.ApplyBal(_bal);
            scope.UpdateRootHash();
            Hash256 root = scope.RootHash;
            complete.GetAwaiter().GetResult();
            if (sink.AccountsReady is { Task.IsCompletedSuccessfully: false }) throw new InvalidOperationException("Account warmup did not signal.");
            return root;
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _container.Dispose();

    private sealed class Sink(bool overlap) : IWorldStateScopeProvider.IAsyncBalReaderSink, IBalHintOptions
    {
        public bool WritesOnly => false;
        public TaskCompletionSource? AccountsReady { get; } = overlap ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        public void OnAccountRead(Address address, Account? account) { }
        public void OnStorageRead(in StorageCell cell, in UInt256 value)
        {
            if (value != UInt256.One) throw new InvalidOperationException("Expected parent storage.");
        }
    }
}
