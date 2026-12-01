// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Synchronization.Blocks;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V74;

/// <summary>EIP-8512 message bounds and this client's local caps.</summary>
public static class Eth74Protocol
{
    public const int MessageIdSpaceSize = Eth74MessageCode.DependencyProofs + 1;

    /// <summary>The EIP-8512 recommended soft limit of a <c>DependencyProofs</c> response (2 MiB).</summary>
    /// <remarks>A responder stops adding proofs once the response reaches it; a single proof may exceed it.</remarks>
    public const int SoftResponseLimit = 2 * 1024 * 1024;

    /// <summary>Proofs per <c>GetDependencyProofs</c>, an implementation-defined limit: a longer request is served for its
    /// first hashes, as EIP-8512 allows a response covering a prefix.</summary>
    public const int MaxProofsPerRequest = BlocksRequest.MaxDependencyProofsPerRequest;

    /// <summary>Hashes a <c>GetDependencyProofs</c> may carry before it is a breach of protocol, a sanity bound as for
    /// <c>eth/71</c> <c>GetBlockAccessLists</c>.</summary>
    internal const int MaxRequestedHashes = SnapMessageLimits.MaxRequestHashes;

    /// <summary>The serving budget per peer, in <see cref="ServeBudgetUnit"/>s per second: a request costs one unit and each
    /// further unit of proofs it is served one more.</summary>
    public const int MaxServedUnitsPerSecond = 4;

    /// <summary>The proof bytes one unit of the serving budget pays for (1 MiB).</summary>
    public const int ServeBudgetUnit = 1024 * 1024;

    /// <summary>How long a peer's requests may queue before further ones are answered with no proofs.</summary>
    public static readonly TimeSpan MaxServeBacklog = TimeSpan.FromSeconds(1);

    /// <summary>The largest valid <c>DependencyProofs</c> message data, checked before decompression.</summary>
    /// <remarks>A responder adds no proof once its entries reach <see cref="SoftResponseLimit"/>, so the last one may take them
    /// past the limit by at most one EIP-8141 <c>MAX_DEPENDENCY_PROOF_BYTES</c> proof and its 4-byte prefix; the rest is the request ID
    /// and the two list prefixes. Peers with a larger soft limit exceed this local cap.</remarks>
    public const int LocalMaxResponseBytes = SoftResponseLimit + Eip8141Constants.MaxDependencyProofBytes + 4 + 19;

    /// <summary>Whether an advertised uncompressed size exceeds this client's cap for an <c>eth/74</c> message, checked before
    /// decompression.</summary>
    public static bool ExceedsMessageLimit(int code, int uncompressedLength) =>
        code == Eth74MessageCode.DependencyProofs && uncompressedLength > LocalMaxResponseBytes;
}
