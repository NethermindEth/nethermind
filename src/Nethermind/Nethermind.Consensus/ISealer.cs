// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus
{
    public interface ISealer
    {
        /// <returns>The sealed block, or <c>null</c> when this sealer could not seal it.</returns>
        Task<Block?> SealBlock(Block block, CancellationToken cancellationToken);

        bool CanSeal(ulong blockNumber, Hash256 parentHash);

        Address Address { get; }
    }
}
