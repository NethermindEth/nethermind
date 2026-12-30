// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Stats;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using ITimer = Nethermind.Core.Timers.ITimer;

namespace Nethermind.Synchronization.Reporting
{
    public class SyncReport : ISyncReport
    {
        private readonly ISyncPeerPool _syncPeerPool;
        private readonly ISyncConfig _syncConfig;
        private readonly IPivot _pivot;
        private readonly IBlockFinder _blockFinder;
        private readonly ITimestamper _timestamper;
        private readonly ulong _syncBehindThresholdSeconds;
        private readonly ulong _caughtUpThresholdSeconds;
        private readonly ILogger _logger;

        private readonly SyncPeersReport _syncPeersReport;
        private int _reportId;
        private const int SyncReportFrequency = 1;
        private const int PeerCountFrequency = 15;
        private const int NoProgressStateSyncReportFrequency = 30;
        private const int SyncAllocatedPeersReportFrequency = 30;
        private const int SyncFullPeersReportFrequency = 120;
        // Gated on elapsed time rather than ticks, as the tick interval depends on the log level.
        internal static readonly TimeSpan SyncBehindReportInterval = TimeSpan.FromMinutes(1);
        internal const ulong SyncBehindThresholdSlots = 25; // 5 min with 12s slots
        internal const ulong CaughtUpThresholdSlots = 4;
        private DateTime? _lastSyncBehindReportTime;
        private bool _isBehind;
        private bool _hasBeenAtTip;
        private (DateTime Time, ulong HeadTimestamp)? _lastCatchUpSample;
        private readonly TimeSpan _defaultReportingIntervals;

        public SyncReport(ISyncPeerPool syncPeerPool, INodeStatsManager nodeStatsManager, ISyncConfig syncConfig, IPivot pivot, IBlockFinder blockFinder, ITimestamper timestamper, IBlocksConfig blocksConfig, ILogManager logManager, ITimerFactory? timerFactory = null)
        {
            _logger = logManager?.GetClassLogger<SyncReport>() ?? throw new ArgumentNullException(nameof(logManager));
            _syncPeerPool = syncPeerPool ?? throw new ArgumentNullException(nameof(syncPeerPool));
            _syncConfig = syncConfig ?? throw new ArgumentNullException(nameof(syncConfig));
            _pivot = pivot ?? throw new ArgumentNullException(nameof(pivot));
            _blockFinder = blockFinder ?? throw new ArgumentNullException(nameof(blockFinder));
            _timestamper = timestamper ?? throw new ArgumentNullException(nameof(timestamper));
            ulong secondsPerSlot = (blocksConfig ?? throw new ArgumentNullException(nameof(blocksConfig))).SecondsPerSlot;
            _syncBehindThresholdSeconds = SyncBehindThresholdSlots * secondsPerSlot;
            _caughtUpThresholdSeconds = CaughtUpThresholdSlots * secondsPerSlot;
            _syncPeersReport = new SyncPeersReport(syncPeerPool, nodeStatsManager, logManager);
            _defaultReportingIntervals = TimeSpan.FromSeconds(_logger.IsDebug ? 1 : 10);
            _timer = (timerFactory ?? TimerFactory.Default).CreateTimer(_defaultReportingIntervals);

            FastBlocksHeaders = new("Old Headers", logManager);
            FastBlocksBodies = new("Old Bodies ", logManager);
            FastBlocksReceipts = new("Old Receipts", logManager);
            FastBlockAccessLists = new("Old Block Access Lists", logManager);
            FullSyncBlocksDownloaded = new("Downloaded", logManager);
            BeaconHeaders = new("Beacon Headers", logManager);

            BeaconHeaders.SetFormat((progress) =>
            {
                ulong numHeadersToDownload = _pivot.PivotNumber.SaturatingSub(_pivot.PivotDestinationNumber) + 1;
                string skipSectionStr = progress.SkippedPerSecond != -1
                    ? $"skipped {progress.SkippedPerSecond,ProgressLogger.SpeedPaddingLength:N0} Blk/s | "
                    : "";
                return $"Beacon Headers from block {_pivot.PivotDestinationNumber} to block {_pivot.PivotNumber} | "
                       + $"{progress.CurrentValue,ProgressLogger.BlockPaddingLength:N0} / {numHeadersToDownload,ProgressLogger.BlockPaddingLength:N0} | " +
                       $"queue {progress.CurrentQueued,ProgressLogger.QueuePaddingLength:N0} | " +
                       $"current {progress.CurrentPerSecond,ProgressLogger.SpeedPaddingLength:N0} Blk/s  | " +
                       skipSectionStr +
                       $"total {progress.TotalPerSecond,ProgressLogger.SpeedPaddingLength:N0} Blk/s";
            });

            StartTime = DateTime.UtcNow;

            _timer.AutoReset = false;
            _timer.Elapsed += TimerOnElapsed;

            if (_syncConfig.SynchronizationEnabled)
            {
                _timer.Start();
            }
        }

        private DateTime StartTime { get; }

        private void TimerOnElapsed(object? sender, EventArgs e)
        {
            if (_reportId % SyncReportFrequency == 0)
            {
                WriteSyncReport();
            }

            DateTime now = _timestamper.UtcNow;
            if (_lastSyncBehindReportTime is not { } lastSyncBehindReport || now - lastSyncBehindReport >= SyncBehindReportInterval)
            {
                _lastSyncBehindReportTime = now;
                WriteSyncBehindReport(now);
            }

            if (_reportId % SyncFullPeersReportFrequency == 0)
            {
                _syncPeersReport.WriteFullReport();
            }
            else if (_reportId % SyncAllocatedPeersReportFrequency == 0)
            {
                _syncPeersReport.WriteAllocatedReport();
            }

            _reportId++;

            _timer.Enabled = true;
        }

        private readonly ITimer _timer;

        public ProgressLogger FastBlocksHeaders { get; init; }

        public ProgressLogger FastBlocksBodies { get; init; }

        public ProgressLogger FastBlocksReceipts { get; init; }

        public ProgressLogger FastBlockAccessLists { get; init; }

        public ProgressLogger FullSyncBlocksDownloaded { get; init; }

        public ProgressLogger BeaconHeaders { get; init; }

        private readonly Lock _syncStatusLock = new();
        private volatile SyncStatus _syncStatus = SyncStatus.Disconnected;

        public SyncStatus SyncStatus => _syncStatus;

        public event EventHandler<SyncStatusChangedEventArgs>? SyncStatusChanged;

        public void SetSyncStatus(SyncStatus mask, SyncStatus value)
        {
            lock (_syncStatusLock)
            {
                SyncStatus previous = _syncStatus;
                _syncStatus = (previous & ~mask) | value;
                try
                {
                    SyncStatusChanged?.Invoke(this, new SyncStatusChangedEventArgs(previous, _syncStatus));
                }
                catch (Exception e)
                {
                    // A failing subscriber must not stop the download that reports its status.
                    if (_logger.IsError) _logger.Error("Sync status subscriber failed", e);
                }
            }
        }

        public async Task WaitUntilSyncStatus(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken)
        {
            TaskCompletionSource completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? _, SyncStatusChangedEventArgs args)
            {
                if (predicate(args.Current)) completionSource.TrySetResult();
            }

            SyncStatusChanged += OnChanged;
            try
            {
                if (predicate(SyncStatus)) return;
                await completionSource.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                SyncStatusChanged -= OnChanged;
            }
        }

        private bool _reportedFastBlocksSummary;
        private uint _nodeInfoType;

        private void WriteSyncReport()
        {
            UpdateMetrics();

            if (!_logger.IsInfo)
            {
                return;
            }

            SyncStatus syncStatus = SyncStatus;
            if (_logger.IsDebug) WriteSyncConfigReport();

            if (!_reportedFastBlocksSummary && HasAllEnded(FastBlocksHeaders, FastBlocksBodies, FastBlocksReceipts, FastBlockAccessLists))
            {
                _reportedFastBlocksSummary = true;
                WriteFastBlocksReport(syncStatus);
            }

            if ((syncStatus | SyncStatus.Full) != SyncStatus.Full)
            {
                if (_reportId % PeerCountFrequency == 0)
                {
                    if (_nodeInfoType++ % 2 == 0)
                    {
                        _logger.Info(_syncPeersReport.MakeSummaryReportForPeers(_syncPeerPool.InitializedPeers, $"Peers: {_syncPeerPool.PeerCount} | with best block: {_syncPeerPool.InitializedPeersCount}"));
                    }
                    else
                    {
                        _logger.Info(_syncPeersReport.MakeDiversityReportForPeers(_syncPeerPool.InitializedPeers, $"Peers: {_syncPeerPool.PeerCount} | node diversity : "));
                    }
                }
            }

            if ((syncStatus & SyncStatus.Disconnected) != 0 && _syncConfig.SynchronizationEnabled)
            {
                WriteNotStartedReport();
            }

            if (_reportId % NoProgressStateSyncReportFrequency == 0)
            {
                WriteStateSyncReport(syncStatus & SyncStatus.StateSync);
            }

            if ((syncStatus & SyncStatus.FastBlocks) != 0)
            {
                WriteFastBlocksReport(syncStatus);
            }

            if ((syncStatus & SyncStatus.Full) == SyncStatus.Full)
            {
                WriteFullSyncReport();
            }

            if ((syncStatus & SyncStatus.BeaconHeaders) == SyncStatus.BeaconHeaders)
            {
                WriteBeaconSyncReport();
            }
        }

        private void UpdateMetrics()
        {
            Metrics.FastHeaders = FastBlocksHeaders.CurrentValue;
            Metrics.FastBodies = FastBlocksBodies.CurrentValue;
            Metrics.FastReceipts = FastBlocksReceipts.CurrentValue;
            Metrics.FastBlockAccessLists = FastBlockAccessLists.CurrentValue;
        }

        private void WriteSyncConfigReport()
        {
            if (!_logger.IsTrace) return;

            bool isFastSync = _syncConfig.FastSync;
            bool bodiesInFastBlocks = _syncConfig.DownloadBodiesInFastSync;
            bool receiptsInFastBlocks = _syncConfig.DownloadReceiptsInFastSync;

            StringBuilder builder = new();
            if (isFastSync)
            {
                builder.Append($"Sync config - fast sync with fast blocks from block {_syncConfig.PivotNumber}");
                if (bodiesInFastBlocks)
                {
                    builder.Append(" + bodies");
                }

                if (receiptsInFastBlocks)
                {
                    builder.Append(" + receipts");
                }
            }
            else
            {
                builder.Append("Sync config - full archive sync");
            }

            if (_logger.IsTrace) _logger.Trace(builder.ToString());
        }

        private void WriteStateSyncReport(SyncStatus stateSyncPhase)
        {
            string? phase = stateSyncPhase switch
            {
                SyncStatus.StateWaiting => "waiting for the headers to reach a recent pivot",
                SyncStatus.SnapRanges => "downloading state ranges",
                SyncStatus.StateHealing => "healing the state",
                SyncStatus.StateVerifying => "verifying the state",
                _ => null
            };

            if (phase is not null) _logger.Info($"State sync: {phase}");
        }

        private void WriteNotStartedReport() => _logger.Info($"Waiting for peers... {Math.Round((DateTime.UtcNow - StartTime).TotalSeconds)}s");

        private void WriteFullSyncReport()
        {
            if (FullSyncBlocksDownloaded.TargetValue == 0)
            {
                return;
            }

            // Guard against ulong wrap when CurrentValue transiently exceeds TargetValue near
            // sync completion; the intent is "suppress logs within 32 blocks of target".
            if (FullSyncBlocksDownloaded.CurrentValue + 32 > FullSyncBlocksDownloaded.TargetValue)
            {
                return;
            }

            FullSyncBlocksDownloaded.LogProgress();
        }

        private void WriteFastBlocksReport(SyncStatus syncStatus)
        {
            LogProgressIfActive(syncStatus, SyncStatus.FastHeaders, FastBlocksHeaders);
            LogProgressIfActive(syncStatus, SyncStatus.FastBodies, FastBlocksBodies);
            LogProgressIfActive(syncStatus, SyncStatus.FastReceipts, FastBlocksReceipts);
            LogProgressIfActive(syncStatus, SyncStatus.FastBlockAccessLists, FastBlockAccessLists);
        }

        private void WriteBeaconSyncReport() => BeaconHeaders.LogProgress();

        private void WriteSyncBehindReport(DateTime now)
        {
            SyncStatus syncStatus = SyncStatus;
            if ((syncStatus & (SyncStatus.Full | SyncStatus.WaitingForBlock)) == 0) return;

            // Head stays at genesis during fast sync, so its age says nothing about sync progress.
            Block? head = _blockFinder.Head;
            if (head is null || head.IsGenesis) return;

            ulong secondsBehind = new UnixTime(now).Seconds.SaturatingSub(head.Timestamp);
            if (secondsBehind <= _caughtUpThresholdSeconds)
            {
                _hasBeenAtTip = true;
                _lastCatchUpSample = null;
                if (_isBehind)
                {
                    _isBehind = false;
                    if (_logger.IsInfo) _logger.Info("Head block is up to date again.");
                }

                return;
            }

            // Between the two thresholds the node is neither reported as behind nor announced as caught up.
            if (secondsBehind <= _syncBehindThresholdSeconds) return;

            _isBehind = true;
            (DateTime Time, ulong HeadTimestamp)? previousSample = _lastCatchUpSample;
            _lastCatchUpSample = (now, head.Timestamp);

            // The head cannot advance until state sync completes, so an estimate would only ever say the gap is not closing.
            string eta = !syncStatus.HaveNotSyncedStateYet() ? FormatCatchUpEta(previousSample, now, head.Timestamp, secondsBehind) : "";
            string message = $"Head block is {FormatSeconds(secondsBehind)} old: the node is behind the chain or the chain is not producing blocks.{eta}";

            // Only a node that had already reached the tip is worth warning about; on a first sync
            // being behind is the expected state and would warn for the whole sync.
            if (_hasBeenAtTip)
            {
                if (_logger.IsWarn) _logger.Warn(message);
            }
            else if (_logger.IsInfo) _logger.Info(message);
        }

        /// <remarks>
        /// Estimated from how much chain time the head advanced since the previous sample:
        /// the gap closes only by the part of that advance exceeding the wall-clock time that passed.
        /// A sample older than two report intervals is ignored, as it would average in a stretch
        /// in which the node was not reporting, e.g. while out of forward sync.
        /// </remarks>
        private static string FormatCatchUpEta((DateTime Time, ulong HeadTimestamp)? previousSample, DateTime now, ulong headTimestamp, ulong secondsBehind)
        {
            if (previousSample is not { } sample || now <= sample.Time || now - sample.Time > 2 * SyncBehindReportInterval) return "";

            double secondsElapsed = (now - sample.Time).TotalSeconds;
            double gapClosedPerSecond = headTimestamp.SaturatingSub(sample.HeadTimestamp) / secondsElapsed - 1;
            if (gapClosedPerSecond <= 0) return " The gap is not closing.";

            return $" Estimated time to catch up: {FormatSeconds((ulong)(secondsBehind / gapClosedPerSecond))}";
        }

        public void Dispose() => _timer.Dispose();

        private static bool HasAllEnded(params ReadOnlySpan<ProgressLogger> progressLoggers)
        {
            foreach (ProgressLogger progressLogger in progressLoggers)
            {
                if (!progressLogger.HasEnded)
                {
                    return false;
                }
            }

            return true;
        }

        private static string FormatSeconds(ulong totalSeconds)
        {
            ulong days = totalSeconds / 86400;
            ulong hours = totalSeconds % 86400 / 3600;
            ulong minutes = totalSeconds % 3600 / 60;
            ulong seconds = totalSeconds % 60;

            if (days >= 1) return $"{days}d {hours}h {minutes}m";
            if (hours >= 1) return $"{hours}h {minutes}m";
            return $"{minutes}m {seconds}s";
        }

        private static void LogProgressIfActive(SyncStatus syncStatus, SyncStatus download, ProgressLogger progressLogger)
        {
            if ((syncStatus & download) != 0 && progressLogger.HasStarted)
            {
                progressLogger.LogProgress();
            }
        }
    }
}
