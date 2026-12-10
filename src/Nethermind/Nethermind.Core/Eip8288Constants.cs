// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Core;

/// <summary>
/// Constants of EIP-8288 (signature aggregation), which lets a block strip the proofs of its EIP-8141
/// <c>LEANSPHINCS_VERIFIER</c> proof frames and prove their claims with one leanVM aggregate, its dependency proof.
/// https://eips.ethereum.org/EIPS/eip-8288
/// </summary>
public static class Eip8288Constants
{
    public const byte LeanSphincsScheme = 0x10;

    /// <summary>EIP-8288 <c>MAX_SIGS_PER_TX</c>: the most distinct dependencies a transaction may have for public mempool admission.</summary>
    public const int MaxSigsPerTx = 16;

    /// <summary>EIP-8288 <c>LEANVM_AGGREGATION_VERSION</c>: the leanVM protocol version whose aggregates this fork verifies.</summary>
    public const uint LeanVmAggregationVersion = 6;

    /// <summary>A dependency as <c>block_deps_hash</c> commits to it: its message, then its leanSPHINCS public key.</summary>
    public const int DependencyLength = 32 + Eip8141Constants.LeanSphincsPublicKeySize;

    /// <summary>EIP-8288 <c>MAX_AGGREGATED_DEPS</c>: <c>MAX_RLP_BLOCK_SIZE // 96</c> (87,381), the dependencies a block may
    /// strip.</summary>
    public const int MaxAggregatedDeps = Eip7934Constants.DefaultMaxRlpBlockSize / 96;

    /// <summary>The most aggregates one leanVM proving step folds (leanVM's <c>MaxChildren</c>).</summary>
    public const int MaxChildrenPerStep = 16;

    /// <summary>EIP-8288 <c>MAX_DEPENDENCY_PROOF_BYTES</c> (1 MiB): the bound on a block's <c>dependency_proof</c>.</summary>
    public const int MaxDependencyProofBytes = 1_048_576;
}
