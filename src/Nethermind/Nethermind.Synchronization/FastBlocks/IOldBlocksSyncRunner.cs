// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Synchronization.FastBlocks;

/// <summary>Downloads the bodies, receipts and block access lists below the sync pivot.</summary>
public interface IOldBlocksSyncRunner
{
    /// <summary>Runs the enabled downloads to completion. Must be called after state sync, with the sync pivot resolved.</summary>
    Task Run(CancellationToken token);
}
