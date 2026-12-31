// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Core.Crypto;

namespace Nethermind.Core.Test.Builders;

/// <summary>Forwards to a wrapped tree and throws an <see cref="IOException"/> from one read of an armed block.</summary>
public sealed class FailingReadBlockTree(IBlockTree inner) : BlockTreeTestDouble(inner)
{
    private Hash256? _failing;

    public void FailNextRead(Hash256? blockHash) => Volatile.Write(ref _failing, blockHash);

    public override Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
    {
        if (Volatile.Read(ref _failing) != blockHash) return base.FindBlock(blockHash, options, blockNumber);
        Volatile.Write(ref _failing, null);
        throw new IOException();
    }
}
