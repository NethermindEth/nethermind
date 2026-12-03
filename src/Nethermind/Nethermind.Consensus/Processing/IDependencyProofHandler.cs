// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Consensus.Processing;

/// <summary>A form of the EIP-8141 block <c>dependency_proof</c>: what it proves and how a produced block builds one.</summary>
/// <remarks>
/// The proof carries no version, so the fork in effect for a block picks the handler.
/// <see cref="BlockDependencyProof"/> checks the proof against the header before a handler sees it.
/// </remarks>
public interface IDependencyProofHandler
{
    /// <summary>Whether this handler reads the dependency proofs of blocks under <paramref name="spec"/>.</summary>
    bool IsActive(IReleaseSpec spec);

    /// <summary>The largest proof this handler reads, at most <see cref="Eip8141Constants.MaxDependencyProofBytes"/>.</summary>
    int MaxBytes { get; }

    /// <summary>Checks a received block's transactions against <paramref name="proof"/> and readies them to execute.</summary>
    /// <param name="block">The block about to execute.</param>
    /// <param name="proof">The proof the header commits to: empty for a block without dependencies, or
    /// <see langword="null"/> for a <paramref name="trusted"/> block that arrived without it.</param>
    /// <param name="trusted">Whether the block is processed without validation, as when tracing.</param>
    /// <returns>Undoes what readying changed once the block has executed, or <see langword="null"/> when nothing did.</returns>
    /// <exception cref="Core.Exceptions.InvalidBlockException">The proof does not prove the block's dependencies.</exception>
    IDisposable? Attach(Block block, byte[]? proof, bool trusted);

    /// <summary>Builds the proof of a block being produced, once its transactions have executed.</summary>
    /// <returns>The proof, empty when nothing in the block depends on one.</returns>
    /// <exception cref="Core.Exceptions.InvalidBlockException">The block's dependencies cannot be proven within <see cref="MaxBytes"/>.</exception>
    byte[] Build(Block block);
}
