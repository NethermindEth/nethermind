// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Eez.Execution;

/// <summary>Serves a release spec as an <see cref="EezReleaseSpec"/> where the chain's rules change it, and unchanged otherwise.</summary>
public sealed class EezSpecProvider(ISpecProvider inner, EezChainRules rules) : IForkAwareSpecProvider
{
    private readonly ConcurrentDictionary<SpecKey, IReleaseSpec> _wrapped = new();
    private readonly ForkActivation[] _transitionActivations = rules.Fork is { } fork
        ? WithFirstEraTimestamp(inner.TransitionActivations, fork.FirstEraTimestamp)
        : inner.TransitionActivations;

    public void UpdateMergeTransitionInfo(ulong? blockNumber, UInt256? terminalTotalDifficulty = null) =>
        inner.UpdateMergeTransitionInfo(blockNumber, terminalTotalDifficulty);

    public ForkActivation? MergeBlockNumber => inner.MergeBlockNumber;
    public ulong TimestampFork => inner.TimestampFork;
    public UInt256? TerminalTotalDifficulty => inner.TerminalTotalDifficulty;
    public IReleaseSpec GenesisSpec => Wrap(inner.GenesisSpec, false);
    public bool GenesisStateUnavailable => inner.GenesisStateUnavailable;
    public ulong? DaoBlockNumber => inner.DaoBlockNumber;
    public ulong? BeaconChainGenesisTimestamp => inner.BeaconChainGenesisTimestamp;
    public ulong NetworkId => inner.NetworkId;
    public ulong ChainId => inner.ChainId;
    public string SealEngine => inner.SealEngine;
    /// <summary>
    /// The legacy chain's transitions and, on a chain that continues it at a fork block, the first era timestamp, so the EIP-2124 fork ID
    /// of the era differs from the legacy chain's.
    /// </summary>
    public ForkActivation[] TransitionActivations => _transitionActivations;
    public IEnumerable<string> AvailableForks => inner is IForkAwareSpecProvider forkAware ? forkAware.AvailableForks : [];

    public IReleaseSpec GetSpec(ForkActivation forkActivation) =>
        Wrap(inner.GetSpec(forkActivation), rules.Fork?.UsesEraSpec(forkActivation) ?? false);

    public bool TryGetForkSpec(string forkName, out IReleaseSpec? spec)
    {
        if (inner is IForkAwareSpecProvider forkAware && forkAware.TryGetForkSpec(forkName, out IReleaseSpec? innerSpec) && innerSpec is not null)
        {
            spec = Wrap(innerSpec, ActivatesInEra(innerSpec));
            return true;
        }

        spec = null;
        return false;
    }

    private bool ActivatesInEra(IReleaseSpec innerSpec)
    {
        if (rules.Fork is not { } fork)
            return false;

        ISpecProvider named = ChainSpecBasedSpecProvider.KnownProvidersByChainId.GetValueOrDefault(inner.ChainId) ?? inner;
        foreach (ForkActivation activation in named.TransitionActivations)
        {
            if (ReferenceEquals(named.GetSpec(activation), innerSpec))
                return fork.UsesEraSpec(activation.Timestamp is { } timestamp ? ForkActivation.TimestampOnly(timestamp) : activation);
        }

        return false;
    }

    /// <summary>
    /// Inserts <paramref name="firstEraTimestamp"/> into the timestamp transitions, which follow the block transitions in ascending order.
    /// Transitions that already hold it, as those of a provider that wraps this one again in a child scope, stay as they are; the fork
    /// startup refuses a legacy fork at the same timestamp (<see cref="ForkAnchor.SharesLegacyForkTimestamp"/>).
    /// </summary>
    private static ForkActivation[] WithFirstEraTimestamp(ForkActivation[] transitions, ulong firstEraTimestamp)
    {
        int index = 0;
        while (index < transitions.Length && (transitions[index].Timestamp is not { } timestamp || timestamp < firstEraTimestamp)) index++;
        if (index < transitions.Length && transitions[index].Timestamp == firstEraTimestamp)
            return transitions;

        ulong lastBlock = transitions.Length == 0 ? 0 : transitions[Math.Max(index - 1, 0)].BlockNumber;
        return [.. transitions.AsSpan(0, index), new ForkActivation(lastBlock, firstEraTimestamp), .. transitions.AsSpan(index)];
    }

    private IReleaseSpec Wrap(IReleaseSpec spec, bool era) =>
        _wrapped.GetOrAdd(new SpecKey(spec, era),
            static (key, r) => EezReleaseSpec.Changes(key.Spec, r, key.Era) ? new EezReleaseSpec(key.Spec, r, key.Era) : key.Spec, rules);

    private readonly record struct SpecKey(IReleaseSpec Spec, bool Era)
    {
        public bool Equals(SpecKey other) => ReferenceEquals(Spec, other.Spec) && Era == other.Era;

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Spec), Era);
    }
}
