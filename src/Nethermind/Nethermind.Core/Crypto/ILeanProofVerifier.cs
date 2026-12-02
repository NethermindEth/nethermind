// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;

namespace Nethermind.Core.Crypto;

/// <summary>Verifies and proves the leanVM aggregates of EIP-8288 dependency aggregation.</summary>
public interface ILeanProofVerifier
{
    /// <summary>Checks that the backend is ready before a configured EIP-8288 fork starts.</summary>
    void EnsureAvailable();

    /// <summary>Whether <paramref name="proof"/> is a leanVM aggregate of exactly the leanSPHINCS claims of
    /// <paramref name="claims"/>, in any order; a subset or superset does not verify.</summary>
    bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims);

    /// <summary>Proves exactly <see cref="AggregationInput.Claims"/> in one leanVM proving step.</summary>
    /// <remarks>On the same seam as verification so a node cannot prove and verify with different backends.</remarks>
    /// <exception cref="LeanProverBusyException">The prover cannot take the proof now.</exception>
    byte[] ProveAggregate(AggregationInput input);
}
