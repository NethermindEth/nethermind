// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Synchronization.FastSync;

/// <summary>Downloads the state, and the headers, bodies, receipts and block access lists below the sync pivot.</summary>
public interface IFastSyncRunner
{
    /// <summary>Runs the enabled downloads to completion. Must be called once the block tree accepts blocks and the sync pivot is resolved.</summary>
    Task Run(CancellationToken token);
}
