// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.Consensus.Producers
{
    public class DevBlockProducer : BlockProducerBase, IDisposable
    {
        private new readonly IBlocksConfig _blocksConfig;

        public DevBlockProducer(
            ITxSource? txSource,
            IBlockchainProcessor? processor,
            IWorldState? stateProvider,
            IBlockTree? blockTree,
            ITimestamper? timestamper,
            ISpecProvider? specProvider,
            IBlocksConfig? blockConfig,
            ILogManager logManager)
            : base(
                txSource,
                processor,
                new NethDevSealEngine(),
                blockTree,
                stateProvider,
                new FollowOtherMiners(specProvider!),
                timestamper,
                specProvider,
                logManager,
                new RandomizedDifficultyCalculator(blockConfig!, ConstantDifficulty.One),
                blockConfig)
        {
            _blocksConfig = blockConfig ?? throw new ArgumentNullException(nameof(blockConfig));
            BlockTree.NewHeadBlock += OnNewHeadBlock;
        }

        private void OnNewHeadBlock(object? sender, BlockEventArgs e)
        {
            if (_blocksConfig.RandomizedBlocks)
            {
                if (Logger.IsInfo)
                    Logger.Info(
                        $"Randomized difficulty for {e.Block.ToString(Block.Format.Short)} is {e.Block.Difficulty}");
            }
        }

        protected override BlockHeader PrepareBlockHeader(BlockHeader parent, PayloadAttributes? payloadAttributes = null)
        {
            BlockHeader header = base.PrepareBlockHeader(parent, payloadAttributes);
            IReleaseSpec spec = _specProvider.GetSpec(header);
            // EIP-4788 requires the field once Cancun is active; there is no beacon chain to supply it
            if (spec.IsBeaconBlockRootAvailable) header.ParentBeaconBlockRoot ??= Hash256.Zero;
            // EIP-4844: without the field the block has no blob base fee, so BLOBBASEFEE is invalid and blob transactions fail
            header.ExcessBlobGas = BlobGasCalculator.CalculateExcessBlobGas(parent, spec);
            return header;
        }

        protected override BlockToProduce PrepareBlock(BlockHeader parent, PayloadAttributes? payloadAttributes = null, IBlockProducer.Flags flags = IBlockProducer.Flags.None)
        {
            BlockToProduce block = base.PrepareBlock(parent, payloadAttributes, flags);
            // EIP-4895 requires the list once Shanghai is active; there is no beacon chain to supply it
            return block.Withdrawals is null && _specProvider.GetSpec(block.Header).WithdrawalsEnabled
                ? new BlockToProduce(block.Header, block.Transactions, block.Uncles, [])
                : block;
        }

        public void Dispose() => BlockTree.NewHeadBlock -= OnNewHeadBlock;

        private class RandomizedDifficultyCalculator(IBlocksConfig blocksConfig, IDifficultyCalculator fallbackDifficultyCalculator) : IDifficultyCalculator
        {
            private readonly IBlocksConfig _blocksConfig = blocksConfig;
            private readonly IDifficultyCalculator _fallbackDifficultyCalculator = fallbackDifficultyCalculator;
            private readonly Random _random = new();

            public UInt256 Calculate(BlockHeader header, BlockHeader parent)
            {
                if (_blocksConfig.RandomizedBlocks)
                {
                    UInt256 change = new((ulong)(_random.Next(100) + 50));
                    return UInt256.Max(1000, UInt256.Max(parent.Difficulty, 1000) / 100 * change);
                }
                else
                {
                    return _fallbackDifficultyCalculator.Calculate(header, parent);
                }
            }
        }
    }
}
