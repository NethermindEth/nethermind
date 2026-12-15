// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Init.Steps;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;

namespace Nethermind.Eez;

/// <summary>
/// Refuses to start an EEZ fork node whose database is not the legacy chain at the fork block, whose fork block has no EEZL2 code,
/// or whose first era timestamp is not on both the legacy chain's and the settlement L1's slot grids.
/// </summary>
[RunnerStepDependencies(typeof(ReviewBlockTree), Optional = true)]
internal sealed class EezForkStartup(EezChainRules rules, IBlockTree blockTree, IStateReader stateReader, IEezL1Api l1, IEezConfig config,
    IBlocksConfig blocksConfig, ITimestamper timestamper, ChainSpec chainSpec) : IStep
{
    private const uint MillisecondsPerSecond = 1000;

    public async Task Execute(CancellationToken cancellationToken)
    {
        if (rules.Fork!.SharesLegacyForkTimestamp(new ChainSpecBasedSpecProvider(chainSpec)))
            Refuse($"the first era timestamp {rules.Fork.FirstEraTimestamp} is also a legacy fork timestamp of the chain spec");
        Verify(rules, blockTree, stateReader, blocksConfig.SecondsPerSlot);
        VerifySlotGrid(rules.Fork!, await l1.GetFinalizedBlock(cancellationToken), config.L1BlockTimeMs, timestamper.UnixTime.Seconds);
    }

    /// <param name="legacySlotSeconds">The slot time of the legacy chain; the first era timestamp starts a legacy slot.</param>
    internal static void Verify(EezChainRules rules, IBlockTree blockTree, IStateReader stateReader, ulong legacySlotSeconds)
    {
        ForkAnchor fork = rules.Fork!;
        BlockHeader? head = blockTree.Head?.Header;
        if (head is null || head.Number < fork.Number)
            Refuse($"the head is below the fork block {fork.Number}");

        BlockHeader? header = blockTree.FindHeader(fork.Number, BlockTreeLookupOptions.RequireCanonical);
        if (header is null)
            Refuse($"the block tree has no canonical block {fork.Number}");
        if (header.Hash != fork.Hash)
            Refuse($"block {fork.Number} is {header.Hash}, the fork file names {fork.Hash}");
        if (header.MixHash is null)
            Refuse($"block {fork.Number} has no prevRandao for the first era block to copy");
        if (fork.FirstEraTimestamp <= header.Timestamp)
            Refuse($"the first era timestamp {fork.FirstEraTimestamp} is not after the fork block timestamp {header.Timestamp}");
        if (legacySlotSeconds == 0 || (fork.FirstEraTimestamp - header.Timestamp) % legacySlotSeconds != 0)
            Refuse($"the first era timestamp {fork.FirstEraTimestamp} is not on the {legacySlotSeconds} s legacy slot grid of the fork block timestamp {header.Timestamp}");
        if (head.Number > fork.Number)
        {
            BlockHeader? first = blockTree.FindHeader(fork.FirstEraNumber, BlockTreeLookupOptions.RequireCanonical);
            if (first is null)
                Refuse($"block {fork.FirstEraNumber} is missing while the head is above the fork block");
            if (first.Timestamp != fork.FirstEraTimestamp || first.ParentBeaconBlockRoot != Keccak.Zero)
                Refuse($"block {fork.FirstEraNumber} has timestamp {first.Timestamp} and parent beacon block root {first.ParentBeaconBlockRoot}, " +
                    $"not the first era timestamp {fork.FirstEraTimestamp} and a zero root: the chain above the fork block is not the EEZ chain");
            return;
        }

        if (header.StateRoot != fork.StateRoot)
            Refuse($"block {fork.Number} has state root {header.StateRoot}, the fork file names {fork.StateRoot}");
        if (!stateReader.HasStateForBlock(header))
            Refuse($"the state of block {fork.Number} is missing");
        if (!stateReader.TryGetAccount(header, rules.Eezl2Address, out AccountStruct account) || !account.HasCode)
            Refuse($"{rules.Eezl2Address} has no code at block {fork.Number}: EEZL2 is deployed before the fork");
        if (account.CodeHash != fork.Eezl2CodeHash)
            Refuse($"{rules.Eezl2Address} has code hash {account.CodeHash} at block {fork.Number}, the fork file names {fork.Eezl2CodeHash}");
    }

    /// <param name="now">The wall clock in Unix seconds; before the first era timestamp, L1 must not have finalized past it.</param>
    internal static void VerifySlotGrid(ForkAnchor fork, EezL1Block? finalized, uint l1BlockTimeMs, ulong now)
    {
        if (finalized is null)
            Refuse("the settlement L1 reports no finalized block to place the first era timestamp on its slot grid");
        if (l1BlockTimeMs == 0 || l1BlockTimeMs % MillisecondsPerSecond != 0)
            Refuse($"{nameof(IEezConfig)}.{nameof(IEezConfig.L1BlockTimeMs)} {l1BlockTimeMs} is not a whole number of seconds");

        EezL1Block block = finalized.Value;
        ulong firstEraTimestamp = fork.FirstEraTimestamp;
        ulong distance = firstEraTimestamp > block.Timestamp ? firstEraTimestamp - block.Timestamp : block.Timestamp - firstEraTimestamp;
        if (distance % (l1BlockTimeMs / MillisecondsPerSecond) != 0)
            Refuse($"the first era timestamp {firstEraTimestamp} is not on the L1 slot grid of the finalized L1 block timestamp {block.Timestamp}");
        if (now < firstEraTimestamp && firstEraTimestamp <= block.Timestamp)
            Refuse($"the first era timestamp {firstEraTimestamp} is not after the finalized L1 block timestamp {block.Timestamp}");
    }

    [DoesNotReturn]
    private static void Refuse(string violation) =>
        throw new InvalidConfigurationException($"The EEZ fork cannot start: {violation}.", ExitCodes.ConflictingConfigurations);
}
