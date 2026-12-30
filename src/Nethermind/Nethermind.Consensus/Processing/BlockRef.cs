// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus.Processing
{
    internal class BlockRef
    {
        public BlockRef(Block block, ProcessingOptions processingOptions = ProcessingOptions.None)
        {
            Block = block;
            ProcessingOptions = processingOptions;
            IsInDb = false;
            BlockHash = block.Hash!;
        }

        public BlockRef(Hash256 blockHash, ProcessingOptions processingOptions = ProcessingOptions.None)
        {
            Block = null;
            IsInDb = true;
            BlockHash = blockHash;
            ProcessingOptions = processingOptions;
        }

        public bool IsInDb { get; set; }
        public Hash256 BlockHash { get; set; }
        public Block? Block { get; set; }
        public ProcessingOptions ProcessingOptions { get; }

        [MemberNotNullWhen(true, nameof(Block))]
        public bool Resolve(IBlockTree blockTree)
        {
            if (IsInDb)
            {
                Block? block = blockTree.FindBlock(BlockHash!, BlockTreeLookupOptions.None);
                if (block is null)
                {
                    return false;
                }

                Block = block;
                IsInDb = false;
            }

            return Block is not null;
        }

        public override string ToString() => Block?.ToString() ?? BlockHash.ToString();
    }
}
