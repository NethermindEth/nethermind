// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using Nethermind.Specs.GnosisForks;

namespace Nethermind.Specs;

public class ChiadoSpecProvider : ForkScheduleSpecProvider
{
    public const ulong BeaconChainGenesisTimestampConst = 0x6343ee4c;
    public const ulong ShanghaiTimestamp = 0x646e0e4c;
    public const ulong CancunTimestamp = 0x65ba8e4c;
    public const ulong PragueTimestamp = 0x67c96e4c;
    public const ulong OsakaTimestamp = 0x69b7ce4c;

    // 0x1559000000000000000000000000000000000000
    public static readonly Address FeeCollector = new((ReadOnlySpan<byte>)[0x15, 0x59, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);

    private ChiadoSpecProvider() : this(new ForkSchedule
    {
        [GenesisBlockNumber] = new London { FeeCollector = FeeCollector },
        [ShanghaiTimestamp] = new ShanghaiGnosis { FeeCollector = FeeCollector },
        [CancunTimestamp] = new CancunGnosis { FeeCollector = FeeCollector },
        [PragueTimestamp] = new PragueGnosis { FeeCollector = FeeCollector, DepositContractAddress = Eip6110Constants.ChiadoDepositContractAddress },
        [OsakaTimestamp] = new OsakaGnosis { FeeCollector = FeeCollector, DepositContractAddress = Eip6110Constants.ChiadoDepositContractAddress },
    })
    { }

    private ChiadoSpecProvider(ForkSchedule schedule) : base(schedule,
        // 231707791542740786049188744689299064356246512
        terminalTotalDifficulty: new UInt256(18446744073375486960ul, 18446744073709551615ul, 680927ul)) =>
        TransitionActivations = schedule.ToTransitionActivations(
            postMergeBlock: GenesisBlockNumber,
            incrementBlockPerTimestampFork: false);

    public override ulong TimestampFork => ShanghaiTimestamp;
    public override ulong NetworkId => BlockchainIds.Chiado;
    public override ulong ChainId => BlockchainIds.Chiado;
    public override ulong? BeaconChainGenesisTimestamp => BeaconChainGenesisTimestampConst;
    public override string SealEngine => SealEngineType.AuRa;

    public static ChiadoSpecProvider Instance => field ??= new();
}
