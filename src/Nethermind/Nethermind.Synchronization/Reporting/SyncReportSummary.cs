// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Synchronization.Reporting
{
    public class SyncReportSummary
    {
        public required string CurrentStage { get; set; }

        /// <summary>The downloads the sync runners are running now.</summary>
        public required string SyncStatus { get; set; }
    }
}
