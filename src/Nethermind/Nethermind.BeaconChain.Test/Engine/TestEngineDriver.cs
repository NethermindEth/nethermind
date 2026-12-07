// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Memory;
using Nethermind.Logging;
using NSubstitute;

namespace Nethermind.BeaconChain.Test.Engine;

internal static class TestEngineDriver
{
    public static readonly BeaconChainSpec Spec = BeaconChainSpec.Sepolia;

    public static EngineDriver Create(ExternalClDetector detector, ulong slot = 0, NodeColumnCustody? custody = null, ILogManager? logManager = null, TimeSpan? forkchoiceTimeout = null, TimeSpan? localColumnsTimeout = null) =>
        new(detector, logManager ?? LimboLogs.Instance, ClockAt(slot), Spec, new FixedCustodySource(custody), Substitute.For<IBlockTree>(), new GCKeeper(NoGCStrategy.Instance, LimboLogs.Instance))
        {
            ForkchoiceTimeout = forkchoiceTimeout ?? TimeSpan.FromSeconds(8),
            LocalColumnsTimeout = localColumnsTimeout ?? TimeSpan.FromSeconds(1),
        };

    private static SlotClock ClockAt(ulong slot) =>
        new(Spec, new ManualTimestamper(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + slot * Spec.SecondsPerSlot)).UtcDateTime));

    internal sealed class FixedCustodySource(NodeColumnCustody? custody) : INodeColumnCustodySource
    {
        public NodeColumnCustody? Current => custody;
    }

    internal sealed class BodyOnlyNotifier : INewPayloadNotifier
    {
        public ExecutionStatus NotifyNewPayload(BeaconBlockBody body) => ExecutionStatus.Valid;
    }
}
