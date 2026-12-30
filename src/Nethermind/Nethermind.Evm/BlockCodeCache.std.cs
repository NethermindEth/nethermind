// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

public sealed partial class BlockCodeCache
{
    static partial void AddDispatchMapCharge(int codeLength, ref long charge)
    {
        // A process-cache hit can attach a map after admission without going through the block cache again.
        if (BasicBlockRunner.CanMapLength(codeLength))
            charge += codeLength + CodeInfo.ExecutionPadding;
    }
}
