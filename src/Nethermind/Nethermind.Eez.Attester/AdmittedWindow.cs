// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Stateless;

namespace Nethermind.Eez.Attester;

internal sealed record AdmittedWindow(ulong FromBlock, ulong ToBlock, byte[] PostBatchCalldata, EezStatelessBlock[] Blocks, (Hash256 Hash, Hash256 ParentHash)[] Claims)
    : IDisposable
{
    internal Hash256? L1ParentHash { get; init; }
    internal ulong? L1TargetTimestamp { get; init; }

    public void Dispose()
    {
        foreach (EezStatelessBlock block in Blocks)
        {
            block.Witness.Dispose();
        }
    }
}
