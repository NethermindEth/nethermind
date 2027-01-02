// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Spec;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.TxPool.Test;

/// <summary>Blocks over a real state, each naming the accounts it touched as block processing does.</summary>
internal sealed class FrameTxRevalidationChain : IDisposable
{
    private readonly IWorldState _state;
    private readonly IContainer _container;
    private readonly TestStateHeaderProvider _stateHeaderProvider = new();
    private readonly Dictionary<Hash256, Block> _byHash = [];
    private ushort _blocks;

    public FrameTxRevalidationChain(ISpecProvider specProvider, Action<IWorldState> genesis)
    {
        SpecProvider = specProvider;
        (IWorldStateScopeProvider scopeProvider, IContainer container) = TestWorldStateFactory.CreateFlatScopeProvider(_stateHeaderProvider);
        _container = container;
        try
        {
            StateManager = _container.Resolve<IWorldStateManager>();
            _state = new WorldState(scopeProvider, LimboLogs.Instance);
            Genesis = Extend(null, genesis);
        }
        catch
        {
            _container.Dispose();
            throw;
        }
    }

    public ISpecProvider SpecProvider { get; }
    public IReleaseSpec Spec => SpecProvider.GenesisSpec;
    public IWorldStateManager StateManager { get; }
    public Block Genesis { get; }

    /// <summary>The block <paramref name="block"/> extends.</summary>
    public Block Parent(Block block) => _byHash[block.ParentHash!];

    public Block Extend(Block? parent, Action<IWorldState> change, Address? beneficiary = null, ulong? timestamp = null, Transaction[]? included = null)
    {
        ulong number = parent is null ? 0 : parent.Number + 1;
        using IDisposable scope = _state.BeginScope(parent?.Header);
        change(_state);
        _state.Commit(Spec);
        _state.CommitTree(number);
        BlockBuilder block = Build.A.Block.WithNumber(number).WithStateRoot(_state.StateRoot).WithBeneficiary(beneficiary ?? Address.Zero)
            .WithBaseFeePerGas(0).WithGasLimit(30_000_000).WithExtraData(BitConverter.GetBytes(_blocks++));
        if (parent is not null) block = block.WithParent(parent);
        if (timestamp.HasValue) block = block.WithTimestamp(timestamp.Value);
        if (included is not null) block = block.WithTransactions(included);
        Block result = block.TestObject;
        result.AccountChanges = _state.GetAccountChanges();
        _byHash[result.Hash!] = result;
        _stateHeaderProvider.Add(result.Header);
        return result;
    }

    public void Dispose() => _container.Dispose();
}

/// <summary>A pool that simulates validation prefixes with the production simulator over a <see cref="FrameTxRevalidationChain"/>.</summary>
/// <param name="recheckAll">Hides every change list from the pool, so each head revalidates every pending frame transaction.</param>
internal sealed class FrameTxRevalidationNode : IAsyncDisposable
{
    private readonly FrameTxRevalidationChain _chain;
    private readonly bool _recheckAll;
    private readonly TestBlockTree _blockTree = new();
    private readonly FrameTxPrefixSimulator _simulator;
    private readonly HeadChangeSimulator _counting;

    public FrameTxRevalidationNode(FrameTxRevalidationChain chain, TxPoolConfig? config = null, bool recheckAll = false, IStateReader? stateReader = null)
    {
        _chain = chain;
        _recheckAll = recheckAll;
        SetHead(chain.Genesis);
        _simulator = new FrameTxPrefixSimulator(new EnvFactory(chain), _blockTree, chain.SpecProvider,
            new TxPoolConfig { FrameTxSimulationTimeoutMs = 0, FrameTxSimulationBudgetPerHeadMs = 0 }, LimboLogs.Instance);
        _counting = new HeadChangeSimulator(_simulator);
        config ??= new TxPoolConfig();
        config.FrameTxMaxVerifyGas = 0;
        WidthLedger = TestFrameTxWidthLedger.For(config);
        Pool = new TxPool(
            new EthereumEcdsa(chain.SpecProvider.ChainId),
            new BlobTxStorage(),
            new ChainHeadInfoProvider(new ChainHeadSpecProvider(chain.SpecProvider, _blockTree), _blockTree, stateReader ?? chain.StateManager.GlobalStateReader, new()) { HasSynced = true },
            config,
            new TxValidator(chain.SpecProvider.ChainId),
            new SpecChangeTxValidator(chain.SpecProvider.ChainId),
            LimboLogs.Instance,
            new TransactionComparerProvider(chain.SpecProvider, _blockTree).GetDefaultComparer(),
            WidthLedger,
            ShouldGossip.Instance,
            frameTxPrefixSimulator: _counting);
    }

    public TxPool Pool { get; }
    public FrameTxWidthLedger WidthLedger { get; }
    public Block Head => _blockTree.Head!;
    public int Simulations => _counting.Count;
    public Hash256[] Pending => [.. Pool.GetPendingTransactions().Select(static tx => tx.Hash!).Order()];

    /// <summary>Answers instead of the EVM while set.</summary>
    public FrameTxSimulationResult? Verdict { set => _counting.Verdict = value; }

    /// <summary>Runs once, after the next simulation and before the pool sees its result.</summary>
    public Action? AfterNextSimulation { set => _counting.AfterNext = value; }

    /// <summary>Moves the head the simulator and the pool's state reads follow, which happens before the pool handles the new head.</summary>
    public void SetHead(Block block)
    {
        _blockTree.Head = block;
        _blockTree.BestSuggestedHeader = block.Header;
    }

    /// <summary>Applies <paramref name="change"/> in a block over the current head.</summary>
    /// <returns>The number of validation prefixes the pool simulated for it.</returns>
    public Task<int> Next(Action<IWorldState> change, Address? beneficiary = null, ulong? timestamp = null) =>
        Process(_chain.Extend(Head, change, beneficiary, timestamp));

    /// <param name="previous">The block <paramref name="block"/> replaces, in a reorganisation.</param>
    /// <returns>The number of validation prefixes the pool simulated.</returns>
    public async Task<int> Process(Block block, Block? previous = null)
    {
        int before = Simulations;
        TaskCompletionSource processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnHead(object? sender, Block head)
        {
            if (head.Hash == block.Hash) processed.TrySetResult();
        }

        Block own = new(block.Header, block.Body) { AccountChanges = _recheckAll || block.AccountChanges is null ? null : [with(block.AccountChanges.Count), .. block.AccountChanges.AsSpan()] };
        Pool.TxPoolHeadChanged += OnHead;
        SetHead(own);
        _blockTree.RaiseBlockAddedToMain(new BlockReplacementEventArgs(own, previous));
        await processed.Task.WaitAsync(TimeSpan.FromMinutes(1));
        Pool.TxPoolHeadChanged -= OnHead;
        if (!SpinWait.SpinUntil(() => Pool.IsRevalidatedFor(block.Header), TimeSpan.FromMinutes(1)))
            throw new TimeoutException($"Pool did not finish revalidation for block {block.Number}.");
        if (_counting.Faulted) throw new InvalidOperationException("The simulator could not run a validation prefix.");
        return Simulations - before;
    }

    public async ValueTask DisposeAsync()
    {
        await Pool.DisposeAsync();
        _simulator.Dispose();
    }

    private sealed class HeadChangeSimulator(IFrameTxPrefixSimulator inner) : IFrameTxPrefixSimulator
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);
        public FrameTxSimulationResult? Verdict { get; set; }
        public Action? AfterNext { get; set; }
        public bool Faulted { get; private set; }

        public FrameTxSimulationResult Simulate(Transaction tx, bool proofsPreVerified = false, bool local = false, CancellationToken token = default, Func<bool>? preempt = null)
        {
            Interlocked.Increment(ref _count);
            FrameTxSimulationResult result = Verdict ?? inner.Simulate(tx, proofsPreVerified, local, token, preempt);
            Faulted |= Verdict is null && result.Outcome == FrameTxSimulationOutcome.Undecided;
            Action? after = AfterNext;
            AfterNext = null;
            after?.Invoke();
            return result;
        }
    }

    /// <summary>An execution environment of its own over the chain's database.</summary>
    private sealed class EnvFactory(FrameTxRevalidationChain chain) : IReadOnlyTxProcessingEnvFactory
    {
        public IReadOnlyTxProcessorSource Create() => new Source(chain);

        private sealed class Source : IReadOnlyTxProcessorSource
        {
            private readonly IWorldStateScopeProvider _scopeProvider;
            private readonly IWorldState _state;
            private readonly ITransactionProcessor _processor;

            public Source(FrameTxRevalidationChain chain)
            {
                IWorldStateScopeProvider scopeProvider = chain.StateManager.CreateResettableWorldState();
                try
                {
                    _scopeProvider = scopeProvider;
                    _state = new WorldState(scopeProvider, LimboLogs.Instance);
                    EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(chain.SpecProvider), chain.SpecProvider, LimboLogs.Instance);
                    _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, chain.SpecProvider, _state, virtualMachine, new EthereumCodeInfoRepository(_state), LimboLogs.Instance);
                }
                catch
                {
                    (scopeProvider as IDisposable)?.Dispose();
                    throw;
                }
            }

            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                scope = new Scope(_processor, _state, _state.BeginScope(baseBlock));
                return true;
            }

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => throw new NotSupportedException();

            public void Dispose() => (_scopeProvider as IDisposable)?.Dispose();
        }

        private sealed class Scope(ITransactionProcessor transactionProcessor, IWorldState worldState, IDisposable closer) : IReadOnlyTxProcessingScope
        {
            public ITransactionProcessor TransactionProcessor => transactionProcessor;
            public IWorldState WorldState => worldState;
            public void Dispose() => closer.Dispose();
        }
    }
}
