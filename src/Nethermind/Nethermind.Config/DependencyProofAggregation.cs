// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Config;

/// <summary>Where this node aggregates the leanSPHINCS witnesses of EIP-8141 claims into EIP-8288 recursive proofs.</summary>
/// <remarks>Affects only what the node produces: every node accepts and verifies blocks with proofs inline or aggregated.</remarks>
public enum DependencyProofAggregation
{
    /// <summary>No aggregation: produced blocks keep their leanSPHINCS proofs inline.</summary>
    None,

    /// <summary>The block producer aggregates its block's leanSPHINCS witnesses into one recursive proof (version <c>0x01</c>)
    /// when the proof is ready and smaller than the proofs it strips, and keeps them inline otherwise.</summary>
    BuilderOnly,

    /// <summary>As <see cref="BuilderOnly"/>, and also aggregates pending transactions into EIP-8437 proof wrappers, relays
    /// them over <c>eth/75</c>, and builds blocks from the transactions they cover.</summary>
    Mempool,
}
