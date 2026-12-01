// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Consensus.Processing;

/// <summary>A version of the EIP-8141 block <c>dependency_proof</c>: what a non-empty proof whose first byte is
/// <see cref="Version"/> proves, and how a block being produced builds one.</summary>
/// <remarks>
/// Registered by the EIP that defines the version. <see cref="BlockDependencyProof"/> checks the proof against the header
/// before a handler sees it, so a handler checks only what the proof means for the block's transactions. A block without
/// dependencies carries the empty proof, which every handler takes as proving nothing.
/// </remarks>
public interface IDependencyProofHandler
{
    /// <summary>The first byte of a non-empty proof of this version.</summary>
    byte Version { get; }

    /// <summary>The largest proof of this version, version byte included, at most
    /// <see cref="Eip8141Constants.MaxDependencyProofBytes"/>.</summary>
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
