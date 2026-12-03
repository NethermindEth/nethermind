// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.Optimism;

/// <remarks>
/// In Optimism Mainnet, the <see cref="BlockHeader.TotalDifficulty"/> gets reset to <c>0</c> in the Bedrock block unlike other chains that went through The Merge fork.
/// Calculation is still the same: the current block's <see cref="BlockHeader.TotalDifficulty"/> is the parent's <see cref="BlockHeader.TotalDifficulty"/> plus the current block's <see cref="BlockHeader.Difficulty"/>.
/// <seealso href="https://github.com/NethermindEth/nethermind/issues/7626"/>
/// </remarks>
public sealed class OptimismSynchronizerModule(ChainSpec chainSpec) : Module
{
    private const ulong OptimismMainnetChainId = 0xA;

    protected override void Load(ContainerBuilder builder)
    {
        if (chainSpec.ChainId == OptimismMainnetChainId)
        {
            OptimismChainSpecEngineParameters parameters = chainSpec.EngineChainSpecParametersProvider
                .GetChainSpecParameters<OptimismChainSpecEngineParameters>();
            ArgumentNullException.ThrowIfNull(parameters.BedrockBlockNumber);

            UInt256 terminalTotalDifficulty = chainSpec.TerminalTotalDifficulty ?? throw new ArgumentNullException(nameof(chainSpec.TerminalTotalDifficulty));
            builder.AddDecorator<ITotalDifficultyStrategy>((_, strategy) =>
                new FixedTotalDifficultyStrategy(
                    strategy,
                    fixesBlockNumber: parameters.BedrockBlockNumber.Value - 1,
                    toTotalDifficulty: terminalTotalDifficulty
                )
            );
        }
    }
}
