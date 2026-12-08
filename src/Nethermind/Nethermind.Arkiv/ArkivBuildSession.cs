// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

/// <summary>
/// A native build session (<see cref="ArkivChain.OpenBuildSession"/>) bound to the store's handle and head it was opened
/// over. Every call runs under the chain's execution lock, one at a time against imports, adoptions, restores and
/// close; once the store's head moves, or the store is reopened or closed, the session is over (aborted natively) and
/// its next <see cref="Apply"/> or <see cref="Finish"/> throws <see cref="ArkivNativeException"/> with
/// <see cref="ArkivStatus.Internal"/>, a local failure, without reaching the store. Disposing it is always safe.
/// </summary>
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

    /// <summary>The number of the block being built.</summary>
    public ulong Number { get; }

    /// <summary>The block the build is over: the store's head when it was opened.</summary>
    public Hash256 ParentHash { get; }

    /// <summary>The native session; 0 once the build is over. Under the chain's execution lock.</summary>
    internal ulong Session { get; private set; }

    /// <summary>The native store handle the session was opened over.</summary>
    internal ulong Handle { get; }

    /// <summary>Why the build is over, once it is.</summary>
    internal string? EndReason { get; private set; }

    /// <summary>
    /// Applies one EIP-2718 transaction from <paramref name="sender"/>, an address's 20 bytes: its encoded receipt, or
    /// <see cref="ArkivNativeException"/> with <see cref="ArkivStatus.InvalidBlock"/> when Arkiv's executor refuses it
    /// (the build goes on). Any other status ends the build. While the build runs, a sender of any other length throws
    /// <see cref="ArgumentException"/> before the store is reached, and the build goes on; once the build is over, its
    /// local failure (<see cref="ArkivStatus.Internal"/>) comes first, whatever the sender.
    /// </summary>
    public byte[] Apply(ReadOnlySpan<byte> transaction, ReadOnlySpan<byte> sender) => _chain.ApplyToBuild(this, transaction, sender);

    /// <summary>Seals the block: its encoded <see cref="ArkivBlockResult"/>. The build is over after this, whatever it answers.</summary>
    public byte[] Finish() => _chain.FinishBuild(this);

    /// <summary>Abandons the build if it is still open; nothing it applied is kept.</summary>
    public void Dispose() => _chain.AbortBuild(this);

    internal void End(string reason)
    {
        Session = 0;
        EndReason = reason;
    }

    /// <summary>
    /// Asks the session to report, when it finishes, every account the block wrote; under the execution lock, and
    /// failing as <see cref="Apply"/> does once the build is over.
    /// </summary>
    internal void ReportAccounts() => _chain.ReportBuildAccounts(this);
}
