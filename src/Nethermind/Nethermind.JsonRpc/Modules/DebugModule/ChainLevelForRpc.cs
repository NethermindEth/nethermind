// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Modules.DebugModule
{
    public class ChainLevelForRpc(ChainLevelInfo chainLevelInfo, Func<BlockInfo, UInt256> getTotalDifficulty)
    {
        public BlockInfoForRpc[] BlockInfos { get; set; } = chainLevelInfo.BlockInfos.Select(bi => new BlockInfoForRpc(bi, getTotalDifficulty(bi))).ToArray();

        public bool HasBlockOnMainChain { get; set; } = chainLevelInfo.HasBlockOnMainChain;
    }
}
