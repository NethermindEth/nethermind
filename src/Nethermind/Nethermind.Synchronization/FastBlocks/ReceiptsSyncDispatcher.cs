// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.FastBlocks
{
    public class ReceiptsSyncDispatcher(ILogManager logManager) : ISyncDownloader<ReceiptsSyncBatch>
    {
        private readonly ILogger Logger = logManager.GetClassLogger<ReceiptsSyncDispatcher>();

        public async Task Dispatch(PeerInfo peerInfo, ReceiptsSyncBatch batch, CancellationToken cancellationToken)
        {
            ISyncPeer peer = peerInfo.SyncPeer;
            batch.ResponseSourcePeer = peerInfo;

            using ArrayPoolList<Hash256> hashes = new(batch.Infos.Length);
            hashes.AddRange(batch.Infos.Where(static i => i is not null).Select(static i => i!.BlockHash));
            if (hashes.Count == 0)
            {
                if (Logger.IsDebug) Logger.Debug($"{batch} - attempted send a request with no hash.");
                return;
            }

            try
            {
                batch.MarkSent(peerInfo);
                batch.Response = await peer.GetReceipts(hashes, batch.ExpectedReceiptCounts, cancellationToken);
            }
            catch (TimeoutException)
            {
                if (!cancellationToken.IsCancellationRequested) batch.RequestTimedOut = true;
                if (Logger.IsDebug) Logger.Debug($"{batch} - request receipts timeout {batch.RequestTime:F2}");
                return;
            }

            if (batch.RequestTime > 1000)
            {
                if (Logger.IsDebug) Logger.Debug($"{batch} - peer is slow {batch.RequestTime:F2}");
            }
        }
    }
}
