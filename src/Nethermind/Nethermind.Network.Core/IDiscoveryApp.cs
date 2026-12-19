// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Core.ServiceStopper;
using Nethermind.Stats.Model;

namespace Nethermind.Network
{
    public interface IDiscoveryApp : INodeSource, IStoppableService
    {
        Task StartAsync();
        /// <returns><see langword="true"/> when the call added or refreshed the node in the active discovery table the DNS feeder budgets for — the discv4 table when discv4 runs, otherwise any table; <see langword="false"/> when it was refused, parked in or discarded from a full bucket's replacement cache, or skipped.</returns>
        bool AddNodeToDiscovery(Node node);
    }
}
