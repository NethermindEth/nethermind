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
        /// <returns>True when the node was admitted to the discovery table the DNS feeder budgets for — the discv4 table when discv4 runs, otherwise any table; false when it was refused or skipped.</returns>
        bool AddNodeToDiscovery(Node node);
    }
}
