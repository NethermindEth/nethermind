// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Synchronization.Reporting
{
    public interface ISyncReport : IDisposable
    {
        ProgressLogger FullSyncBlocksDownloaded { get; }

        ProgressLogger FastBlocksHeaders { get; }

        ProgressLogger FastBlocksBodies { get; }

        ProgressLogger FastBlocksReceipts { get; }

        ProgressLogger FastBlockAccessLists { get; }

        ProgressLogger BeaconHeaders { get; }

    }
}
