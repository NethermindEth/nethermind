// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;

namespace Nethermind.State.OverridableEnv;

public class OverridableEnvFactory(IWorldStateManager worldStateManager, ILifetimeScope parentLifetimeScope, ISpecProvider specProvider, IPrefixStateSeedSource? prefixSeeds = null)
    : IOverridableEnvFactory, ITraceEnvFactory
{
    public IOverridableEnv Create() => Create(readOverlay: null, merkleizeOverrides: true);

    public IOverridableEnv CreateForTracing() => Create(prefixSeeds is { Enabled: true } ? new StateReadOverlaySlot() : null, merkleizeOverrides: false);

    private IOverridableEnv Create(StateReadOverlaySlot? readOverlay, bool merkleizeOverrides)
    {
        bool hasScopedWorld = parentLifetimeScope.IsRegistered<IOverridableWorldScope>();

        ILifetimeScope childLifetimeScope = parentLifetimeScope.BeginLifetimeScope(builder =>
        {
            if (!hasScopedWorld)
                builder.AddScoped<IOverridableWorldScope>(_ => worldStateManager.CreateOverridableWorldScope());

            builder.Register(context =>
                {
                    IWorldStateScopeProvider worldState = context.Resolve<IOverridableWorldScope>().WorldState;
                    return readOverlay is null ? worldState : new OverlaidScopeProvider(worldState, readOverlay);
                })
                .As<IWorldStateScopeProvider>()
                .InstancePerLifetimeScope()
                .ExternallyOwned();

            builder
                .AddScoped<CodeOverrideStore>()
                .AddDecorator<ICodeInfoRepository, OverridableCodeInfoRepository>()
                .AddScoped<IOverridableCodeInfoRepository, ICodeInfoRepository>((codeInfoRepo) =>
                    codeInfoRepo as OverridableCodeInfoRepository
                    ?? throw new InvalidOperationException($"{nameof(ICodeInfoRepository)} must be decorated by {nameof(OverridableCodeInfoRepository)}."));
        });

        try
        {
            IOverridableWorldScope overridableScope = childLifetimeScope.Resolve<IOverridableWorldScope>();
            return new OverridableEnv(overridableScope, childLifetimeScope, specProvider, new OverridableSpecProvider(specProvider), readOverlay, merkleizeOverrides);
        }
        catch
        {
            childLifetimeScope.Dispose();
            throw;
        }
    }

    private class OverridableEnv(
        IOverridableWorldScope overridableScope,
        ILifetimeScope childLifetimeScope,
        ISpecProvider specProvider,
        OverridableSpecProvider overridableSpecProvider,
        StateReadOverlaySlot? readOverlay,
        bool merkleizeOverrides
    ) : Module, IOverridableEnv, IDisposable
    {
        private IDisposable? _worldScopeCloser;
        // Set by a completed Reset, so TryOpen skips resetting an env its last scope already reset.
        private bool _isClean = true;
        private readonly IOverridableCodeInfoRepository _codeInfoRepository = childLifetimeScope.Resolve<IOverridableCodeInfoRepository>();
        private readonly CodeOverrideStore _codeOverrides = childLifetimeScope.Resolve<CodeOverrideStore>();
        private readonly IWorldState _worldState = childLifetimeScope.Resolve<IWorldState>();

        public bool TryBuildAndOverride(BlockHeader? header, Dictionary<Address, AccountOverride>? stateOverride, IReleaseSpec? specOverride, BlockOverride? blockOverride, [NotNullWhen(true)] out IDisposable? scope)
        {
            // Open the scope on the real base block first (its committed (number, root) state), then apply the block
            // override (e.g. eth_call blockOverride.number) on top.
            if (!TryOpen(specOverride, () => _worldState.TryBeginScope(header, out _worldScopeCloser)))
            {
                scope = null;
                return false;
            }

            try
            {
                if (header is not null)
                {
                    blockOverride?.ApplyOverrides(header);

                    // Root-based readers also need the unchanged state at an overridden block number.
                    if (stateOverride is not null || (merkleizeOverrides && blockOverride is not null))
                    {
                        _worldState.ApplyStateOverrides(_codeInfoRepository, stateOverride, specProvider.GetSpec(header), header.Number, merkleizeOverrides);
                        if (merkleizeOverrides) header.StateRoot = _worldState.StateRoot;
                    }
                }

                scope = new Scope(this);
                return true;
            }
            catch
            {
                Reset();
                throw;
            }
        }

        public bool TryBuildAndOverrideAtTarget(BlockHeader targetBlock, Dictionary<Address, AccountOverride>? stateOverride, IReleaseSpec? specOverride, [NotNullWhen(true)] out IDisposable? scope)
        {
            if (!TryOpen(specOverride, () => _worldState.TryBeginScopeAtTarget(targetBlock, out _worldScopeCloser)))
            {
                scope = null;
                return false;
            }

            try
            {
                // Committed on top of the parent state at the target's height, where the target's own commit lands too.
                if (stateOverride is not null)
                {
                    _worldState.ApplyStateOverrides(_codeInfoRepository, stateOverride, specProvider.GetSpec(targetBlock), targetBlock.Number, merkleizeOverrides);
                }

                scope = new Scope(this);
                return true;
            }
            catch
            {
                Reset();
                throw;
            }
        }

        private bool TryOpen(IReleaseSpec? specOverride, Func<bool> beginScope)
        {
            if (_worldScopeCloser is not null) throw new InvalidOperationException("Previous overridable world scope was not closed");

            if (!_isClean) Reset();
            _isClean = false;

            if (specOverride is not null)
                overridableSpecProvider.SetOverride(specOverride);

            if (beginScope()) return true;

            Reset();
            return false;
        }

        private class Scope(OverridableEnv env) : IDisposable
        {
            public void Dispose() => env.Reset();
        }

        private void Reset()
        {
            readOverlay?.Disarm();
            _codeInfoRepository.ResetOverrides();
            overridableSpecProvider.ResetOverride();

            _worldScopeCloser?.Dispose();
            _worldScopeCloser = null;
            overridableScope.ResetOverrides();
            _isClean = true;
        }

        protected override void Load(ContainerBuilder builder)
        {
            builder
                .AddScoped<IWorldState>(_worldState)
                .AddScoped<IStateReader>(overridableScope.GlobalStateReader)
                .AddScoped<IOverridableEnv>(this)
                .AddScoped<ICodeInfoRepository>(_codeInfoRepository)
                .AddScoped<IOverridableCodeInfoRepository>(_codeInfoRepository)
                .AddScoped<CodeOverrideStore>(_codeOverrides)
                .AddScoped<ISpecProvider>(overridableSpecProvider);

            if (readOverlay is not null) builder.AddScoped<StateReadOverlaySlot>(readOverlay);
        }

        public void Dispose() =>
            // Note: This is the env's dispose, not the scope dispose.
            childLifetimeScope.Dispose();
    }
}
