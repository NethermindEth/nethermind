// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

/// <summary>A native build over the store's head, opened by <see cref="ArkivChain.OpenBuildSession"/>.</summary>
/// <remarks>
/// Every call runs under the chain's execution lock. Once the head moves or the store is closed or opened again the build
/// is over, and its next call throws <see cref="ArkivStatus.Internal"/> without reaching the store.
/// </remarks>
public sealed class ArkivBuildSession : IDisposable
{
    private readonly ArkivChain _chain;

    internal ArkivBuildSession(ArkivChain chain, ulong session, ulong handle, ulong number, Hash256 parentHash)
    {
        _chain = chain;
        Session = session;
        Handle = handle;
        Number = number;
        ParentHash = parentHash;
    }

    public ulong Number { get; }

    public Hash256 ParentHash { get; }

    /// <summary>The native session; 0 once the build is over. Under the chain's execution lock.</summary>
    internal ulong Session { get; private set; }

    internal ulong Handle { get; }

    internal string? EndReason { get; private set; }

    /// <summary>Applies one EIP-2718 transaction and returns its encoded receipt.</summary>
    /// <remarks>The build goes on after <see cref="ArkivStatus.InvalidBlock"/>, Arkiv's refusal of the transaction; any other status ends it.</remarks>
    /// <exception cref="ArgumentException"><paramref name="sender"/> is not an address's 20 bytes.</exception>
    public byte[] Apply(ReadOnlySpan<byte> transaction, ReadOnlySpan<byte> sender) => _chain.ApplyToBuild(this, transaction, sender);

    /// <summary>Seals the block and returns its encoded <see cref="ArkivBlockResult"/>; the build is then over, whatever the answer.</summary>
    public byte[] Finish() => _chain.FinishBuild(this);

    public void Dispose() => _chain.AbortBuild(this);

    internal void End(string reason)
    {
        Session = 0;
        EndReason = reason;
    }
}
