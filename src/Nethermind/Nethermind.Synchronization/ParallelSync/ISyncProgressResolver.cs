// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]
namespace Nethermind.Synchronization.ParallelSync
{
    public interface ISyncProgressResolver : IFullStateFinder
    {
        ulong FindBestHeader();

        ulong FindBestFullBlock();

        bool IsFastBlocksHeadersFinished();

        bool IsFastBlocksBodiesFinished();

        bool IsFastBlocksReceiptsFinished();

        bool IsFastBlockAccessListsFinished();

        bool IsLoadingBlocksFromDb();

        ulong FindBestProcessedBlock();

        UInt256 ChainDifficulty { get; }
        UInt256? BestHeaderDifficulty => ChainDifficulty;

        UInt256? GetTotalDifficulty(Hash256 blockHash);

        void RecalculateProgressPointers();

        (ulong BlockNumber, Hash256? BlockHash) SyncPivot { get; }

        /// <summary>The downloads the sync runners are running now.</summary>
        SyncStatus SyncStatus { get; }
    }
}
