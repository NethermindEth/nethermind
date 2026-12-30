// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Config;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Synchronization;

public static class IProcessExitSourceExtensions
{
    public static void WatchForExit(
        this IProcessExitSource exitSource,
        ISyncReport syncReport,
        ILogManager logManager,
        TimeSpan? exitConditionDuration = null)
    {
        ILogger logger = logManager.GetClassLogger(typeof(IProcessExitSourceExtensions));

        // Usually there are time where the mode changed to WaitingForBlock temporarily. So there need to be a small
        // wait to make sure the sync really is completed.
        exitConditionDuration ??= TimeSpan.FromSeconds(5);

        DateTime lastExitConditionTime = DateTime.MaxValue;
        syncReport.SyncStatusChanged += ((sender, args) =>
        {
            if (args.Current is SyncStatus.WaitingForBlock or SyncStatus.None)
            {
                if (lastExitConditionTime == DateTime.MaxValue)
                {
                    lastExitConditionTime = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastExitConditionTime > exitConditionDuration)
                {
                    logger.Info($"Sync finished. Exiting....");
                    exitSource.Exit(0);
                }
            }
            else
            {
                lastExitConditionTime = DateTime.MaxValue;
            }
        });
    }
}
