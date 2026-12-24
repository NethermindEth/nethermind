// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Nethermind.Blockchain.Contracts;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Consensus.AuRa.Rewards
{
    public class AuRaRewardCalculator : IRewardCalculator
    {
        private readonly StaticRewardCalculator _blockRewardCalculator;
        private readonly IList<IRewardContract> _contracts;

        /// <summary>Creates a calculator whose reward contract calls are not limited by gas.</summary>
        public AuRaRewardCalculator(AuRaChainSpecEngineParameters auRaParameters, ITransactionProcessor transactionProcessor)
            : this(auRaParameters, transactionProcessor, gasLimit: null)
        {
        }

        public AuRaRewardCalculator(AuRaChainSpecEngineParameters auRaParameters, ITransactionProcessor transactionProcessor, RewardContractGasLimit? gasLimit = null)
        {
            ArgumentNullException.ThrowIfNull(auRaParameters);
            ArgumentNullException.ThrowIfNull(transactionProcessor);
            ulong contractGasLimit = gasLimit?.Value ?? CallableContract.UnlimitedGas;

            IList<IRewardContract> BuildTransitions()
            {
                List<IRewardContract> contracts = [];

                if (auRaParameters.BlockRewardContractTransitions is not null)
                {
                    contracts.AddRange(auRaParameters.BlockRewardContractTransitions.Select(t => new RewardContract(transactionProcessor, t.Value, t.Key, contractGasLimit)));
                    CollectionsMarshal.AsSpan(contracts).Sort(default(ActivatedAtComparer<IRewardContract, ulong>));
                }

                if (auRaParameters.BlockRewardContractAddress is not null)
                {
                    ulong contractTransition = auRaParameters.BlockRewardContractTransition ?? 0;
                    if (contractTransition > (contracts.FirstOrDefault()?.Activation ?? ulong.MaxValue))
                    {
                        throw new ArgumentException($"{nameof(auRaParameters.BlockRewardContractTransition)} provided for {nameof(auRaParameters.BlockRewardContractAddress)} is higher than first {nameof(auRaParameters.BlockRewardContractTransitions)}.");
                    }

                    contracts.Insert(0, new RewardContract(transactionProcessor, auRaParameters.BlockRewardContractAddress, contractTransition, contractGasLimit));
                }

                return contracts;
            }

            ArgumentNullException.ThrowIfNull(auRaParameters);
            _contracts = BuildTransitions();
            _blockRewardCalculator = new StaticRewardCalculator(auRaParameters.BlockReward);
        }

        public bool UsesRewardContract(BlockHeader header) => !header.IsGenesis && _contracts.TryGetForBlock(header.Number, out _);

        public BlockReward[] CalculateRewards(Block block)
        {
            if (block.IsGenesis)
            {
                return [];
            }

            return _contracts.TryGetForBlock(block.Number, out IRewardContract? contract)
                ? CalculateRewardsWithContract(block, contract)
                : _blockRewardCalculator.CalculateRewards(block);
        }


        private static BlockReward[] CalculateRewardsWithContract(Block block, IRewardContract contract)
        {
            (Address[] beneficiaries, ushort[] kinds) GetBeneficiaries()
            {
                int length = block.Uncles.Length + 1;

                Address[] beneficiariesList = new Address[length];
                ushort[] kindsList = new ushort[length];
                beneficiariesList[0] = block.Beneficiary!;
                kindsList[0] = BenefactorKind.Author;

                for (int i = 0; i < block.Uncles.Length; i++)
                {
                    BlockHeader uncle = block.Uncles[i];
                    if (BenefactorKind.TryGetUncle(block.Number - uncle.Number, out ushort kind))
                    {
                        beneficiariesList[i + 1] = uncle.Beneficiary!;
                        kindsList[i + 1] = kind;
                    }
                }

                return (beneficiariesList, kindsList);
            }

            (Address[] beneficiaries, ushort[] kinds) = GetBeneficiaries();
            (Address[] addresses, Int256.UInt256[] rewards) = contract.Reward(block.Header, beneficiaries, kinds);

            BlockReward[] blockRewards = new BlockReward[addresses.Length];
            for (int index = 0; index < addresses.Length; index++)
            {
                Address address = addresses[index];
                blockRewards[index] = new BlockReward(address, rewards[index], BlockRewardType.External);
            }

            return blockRewards;
        }

        public static class BenefactorKind
        {
            public const ushort Author = 0;
            public const ushort EmptyStep = 2;
            public const ushort External = 3;
            private const ushort uncleOffset = 100;
            private const ushort minDistance = 1;
            private const ushort maxDistance = 6;

            public static bool TryGetUncle(ulong distance, out ushort kind)
            {
                if (IsValidDistance(distance))
                {
                    kind = (ushort)(uncleOffset + distance);
                    return true;
                }

                kind = 0;
                return false;
            }

            public static BlockRewardType ToBlockRewardType(ushort kind) => kind switch
            {
                Author => BlockRewardType.Block,
                External => BlockRewardType.External,
                EmptyStep => BlockRewardType.EmptyStep,
                ushort uncle when IsValidDistance((ulong)(uncle - uncleOffset)) => BlockRewardType.Uncle,
                _ => throw new ArgumentException($"Invalid BlockRewardType for kind {kind}", nameof(kind)),
            };

            private static bool IsValidDistance(ulong distance) => distance >= minDistance && distance <= maxDistance;
        }
    }
}
