// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>The EIP-8288 aggregation a block builder runs over its block's leanSPHINCS signatures and proven aggregates,
/// in leanVM proving steps.</summary>
/// <remarks>leanVM proves an exact claim list in each step and discards covered claims that it does not list, so a
/// statement is reached by listing it in the last step; no step proves an empty list.</remarks>
public static class DependencyProofAggregator
{
    /// <summary>Aggregates one leanVM step folds: leanVM's limit.</summary>
    internal const int FanIn = Eip8288Constants.MaxChildrenPerStep;

    /// <summary>Signatures one leaf step takes at most, a local bound on a single step's work and memory.</summary>
    internal const int MaxLeafSignatures = 256;

    // Relative proving costs that rank alternative inputs: folding an aggregate in a step costs about as much as proving
    // several signatures.
    internal const int SignatureCost = 1;
    internal const int MergeCost = 9;

    /// <summary>Estimates the relative proving cost of an input from its signatures and the aggregates folded in.</summary>
    /// <remarks>Ranks alternative inputs for the same statement only.</remarks>
    public static long EstimatedCost(AggregationInput input)
    {
        long leaves = (input.Deps.Count + MaxLeafSignatures - 1) / MaxLeafSignatures;
        long nodes = leaves + input.RecursiveProofs.Count;
        long merges = nodes <= 1 ? 0 : (nodes - 2) / (FanIn - 1) + 1;
        return (long)input.Deps.Count * SignatureCost + (input.RecursiveProofs.Count + merges) * MergeCost;
    }

    /// <summary>The input proving exactly <paramref name="required"/> from raw signatures and already proven aggregates,
    /// so a changed dependency set is proven by extending earlier ones.</summary>
    /// <param name="deps">The dependencies with raw signatures, index for index with <paramref name="witnesses"/>.</param>
    /// <param name="witnesses">The raw leanSPHINCS signatures.</param>
    /// <param name="required">The final dependency set.</param>
    /// <param name="parents">The proven aggregates to extend, if any.</param>
    /// <exception cref="ArgumentException">A required dependency has neither a signature nor a parent's proof.</exception>
    public static AggregationInput Combine(IReadOnlyList<AggregatedDependency> deps, IReadOnlyList<ReadOnlyMemory<byte>> witnesses,
        IReadOnlyList<AggregatedDependency> required, params ReadOnlySpan<RecursiveProofInput> parents)
    {
        HashSet<AggregatedDependency> wanted = [.. required];
        HashSet<AggregatedDependency> covered = [];
        List<RecursiveProofInput> recursive = [];
        foreach (RecursiveProofInput proven in parents)
        {
            recursive.Add(proven);
            covered.UnionWith(proven.InnerDeps);
        }

        List<AggregatedDependency> direct = [];
        List<ReadOnlyMemory<byte>> directWitnesses = [];
        for (int i = 0; i < deps.Count; i++)
        {
            if (!wanted.Contains(deps[i]) || !covered.Add(deps[i])) continue;
            direct.Add(deps[i]);
            directWitnesses.Add(witnesses[i]);
        }

        if (!wanted.IsSubsetOf(covered))
            throw new ArgumentException("Required dependencies are not covered by the aggregation inputs", nameof(required));

        return new()
        {
            Deps = direct,
            Witnesses = directWitnesses,
            RecursiveProofs = recursive,
            Claims = Eip8288Dependencies.Canonicalize(wanted)
        };
    }

    /// <summary>Proves exactly <paramref name="input"/>'s claims, in as many leanVM steps as its size needs.</summary>
    /// <remarks>Signatures fold in the fewest equal leaves of at most <see cref="MaxLeafSignatures"/>, and aggregates merge
    /// <see cref="FanIn"/> to a step, each step keeping only the claims the statement needs.</remarks>
    public static byte[] Prove(AggregationInput input, ILeanProofVerifier verifier, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Deps.Count != input.Witnesses.Count) throw new ArgumentException("Witness count mismatch", nameof(input));
        if (input.RecursiveProofs.Count <= FanIn && input.Deps.Count <= MaxLeafSignatures) return verifier.ProveAggregate(input);

        HashSet<AggregatedDependency> wanted = [.. input.Claims];
        List<RecursiveProofInput> children = [];
        foreach (RecursiveProofInput child in input.RecursiveProofs)
        {
            // A child proving none of the statement adds nothing, and a step must prove something.
            if (Retained(child.InnerDeps).Count != 0) children.Add(child);
        }

        int leaves = Math.Max(1, (input.Deps.Count + MaxLeafSignatures - 1) / MaxLeafSignatures);
        int leafSize = Math.Max(1, (input.Deps.Count + leaves - 1) / leaves);
        for (int offset = 0; offset < input.Deps.Count; offset += leafSize)
        {
            int count = Math.Min(leafSize, input.Deps.Count - offset);
            List<AggregatedDependency> deps = [];
            List<ReadOnlyMemory<byte>> witnesses = [];
            for (int i = offset; i < offset + count; i++)
            {
                deps.Add(input.Deps[i]);
                witnesses.Add(input.Witnesses[i]);
            }

            children.Add(Step(new() { Deps = deps, Witnesses = witnesses, Claims = Retained(deps) }));
        }

        while (children.Count > FanIn)
        {
            List<RecursiveProofInput> next = [];
            for (int offset = 0; offset < children.Count; offset += FanIn)
            {
                List<RecursiveProofInput> batch = children.GetRange(offset, Math.Min(FanIn, children.Count - offset));
                if (batch.Count == 1)
                {
                    next.Add(batch[0]);
                    continue;
                }

                List<AggregatedDependency> deps = [];
                foreach (RecursiveProofInput child in batch) deps.AddRange(child.InnerDeps);
                next.Add(Step(new() { RecursiveProofs = batch, Claims = Retained(deps) }));
            }

            children = next;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return verifier.ProveAggregate(new AggregationInput { RecursiveProofs = children, Claims = input.Claims });

        List<AggregatedDependency> Retained(IEnumerable<AggregatedDependency> dependencies)
        {
            List<AggregatedDependency> retained = [];
            foreach (AggregatedDependency dependency in dependencies)
            {
                if (wanted.Contains(dependency)) retained.Add(dependency);
            }

            return Eip8288Dependencies.Canonicalize(retained);
        }

        RecursiveProofInput Step(AggregationInput step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(step.Claims, verifier.ProveAggregate(step));
        }
    }
}
