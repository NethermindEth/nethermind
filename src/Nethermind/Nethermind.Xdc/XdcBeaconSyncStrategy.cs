// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization;
using System.Threading;

namespace Nethermind.Xdc;

public class XdcBeaconSyncStrategy(
    ISyncConfig syncConfig,
    IBlockTree blockTree,
    IStateReader stateReader,
    IEpochSwitchManager epochSwitchManager,
    ISpecProvider specProvider,
    ILogManager logManager) : IBeaconSyncStrategy
{
    private readonly ISyncConfig _syncConfig = syncConfig;
    private readonly IBlockTree _blockTree = blockTree;
    private readonly IStateReader _stateReader = stateReader;
    private readonly IEpochSwitchManager _epochSwitchManager = epochSwitchManager;
    private readonly ISpecProvider _specProvider = specProvider;
    private readonly ILogger _logger = logManager.GetClassLogger<XdcBeaconSyncStrategy>();
    private readonly Lock _lock = new();

    private bool _rewardBodiesAvailable;
    private XdcBlockHeader? _nextHeaderToCheck;
    private int _epochSwitchesPassed;
    private bool _waitLogged;

    public bool ShouldBeInBeaconHeaders() => false;

    /// <summary>
    /// Holds full sync back after fast sync until the pre-pivot bodies the first epoch rewards need are stored.
    /// </summary>
    /// <remarks>
    /// The epoch reward at the first epoch switch after the pivot counts signing transactions in every block back to
    /// the second epoch switch below it, so bodies down to one block above that switch must exist. Old bodies sync
    /// stores them, starting at the pivot, but full sync is otherwise allowed to start before it does.
    /// Beacon control stops full sync and leaves the fast headers, bodies and receipts syncs running.
    /// </remarks>
    public bool ShouldBeInBeaconModeControl()
    {
        lock (_lock)
        {
            return !AreRewardBodiesAvailable();
        }
    }

    public bool IsBeaconSyncFinished(BlockHeader? blockHeader) => true;

    public bool MergeTransitionFinished => false;

    public ulong? GetTargetBlockHeight() => _syncConfig.PivotNumber > 0 ? _syncConfig.PivotNumber : null;

    public Hash256? GetFinalizedHash() => null;

    public Hash256? GetHeadBlockHash() => null;

    private bool AreRewardBodiesAvailable()
    {
        if (_rewardBodiesAvailable) return true;

        ulong pivotNumber = _syncConfig.PivotNumber;
        if (!_syncConfig.FastSync || pivotNumber == 0 || _blockTree.Head?.Number > pivotNumber)
            return _rewardBodiesAvailable = true;

        if (_nextHeaderToCheck is null)
        {
            // Until the pivot state is synced, fast and state sync must run unhindered.
            if (_blockTree.FindHeader(pivotNumber) is not XdcBlockHeader pivotHeader || !_stateReader.HasStateForBlock(pivotHeader))
                return true;

            _nextHeaderToCheck = pivotHeader;
        }

        XdcBlockHeader header = _nextHeaderToCheck;
        while (true)
        {
            bool countedEpochSwitch = _epochSwitchManager.IsEpochSwitchAtBlock(header)
                && header.Number != _specProvider.GetXdcSpec(header).SwitchBlock + 1;
            if (countedEpochSwitch && _epochSwitchesPassed == 1)
                break;

            if (!_blockTree.HasBlock(header.Number, header.Hash!))
                return WaitFor(header, pivotNumber);

            if (header.Number == 0) break;

            if (_blockTree.FindHeader(header.ParentHash!, header.Number - 1) is not XdcBlockHeader parent)
                return WaitFor(header, pivotNumber);

            if (countedEpochSwitch) _epochSwitchesPassed++;
            header = parent;
        }

        if (_logger.IsInfo) _logger.Info($"Bodies below pivot {pivotNumber} needed for the first epoch rewards are stored; full sync can start.");
        _nextHeaderToCheck = null;
        return _rewardBodiesAvailable = true;
    }

    private bool WaitFor(XdcBlockHeader header, ulong pivotNumber)
    {
        _nextHeaderToCheck = header;
        if (!_waitLogged && _logger.IsInfo)
            _logger.Info($"Full sync waits for old bodies sync to store block {header.Number} and the blocks below it that the first epoch rewards after pivot {pivotNumber} need.");
        _waitLogged = true;
        return false;
    }
}
