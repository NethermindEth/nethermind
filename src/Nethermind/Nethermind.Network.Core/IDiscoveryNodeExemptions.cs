// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Network;

/// <summary>
/// Live lookup for nodes exempt from discovery subnet limits.
/// Implemented by the full client; slim hosts use <see cref="NullDiscoveryNodeExemptions"/>.
/// </summary>
public interface IDiscoveryNodeExemptions
{
    /// <summary>Returns <see langword="true"/> when a managed trusted node has <paramref name="nodeId"/> as its identity.</summary>
    bool IsExempt(PublicKey nodeId);

    /// <summary>Raised after a node's exemption is revoked so routing tables can evict it if it no longer fits.</summary>
    event EventHandler<PublicKey>? ExemptionRevoked;
}
